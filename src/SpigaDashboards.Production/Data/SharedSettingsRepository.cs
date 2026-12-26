using System.Data;
using Dapper;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace SpigaDashboards.App.Data;

public class SharedSettingsRow
{
    public int Version { get; set; }
    public string Json { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

// AppSharedSettings: one row (Id = 1) holding SharedSettings as JSON and a
// version bumped on every save, so a PC sees a change with one tiny query
// and a save made from stale values is refused instead of overwriting.
// In the application database (spiga_suivi), created by its migrations; the
// production database "stats" is only read -- except while PCs still run
// 2.0, which keep these settings in stats: then every PC uses them there
// (PlantDataLocation).
public class SharedSettingsRepository
{
    private readonly PlantDataLocation _location;

    // appData: the application database; live: the production database.
    public SharedSettingsRepository(IDbConnectionFactory appData, IDbConnectionFactory live)
    {
        _location = new PlantDataLocation(appData, live);
    }

    // What names this team, in both databases (confirmation of a rename).
    public async Task<IReadOnlyList<TeamUse>> UsesOfTeamAsync(string team)
        => await TeamRenames.CountAsync(_location.ApplicationDatabase, await OldPlaceAsync(), team);

    public Task<long> ClashingSheetsAsync(TeamRename rename) => TeamRenames.ClashingSheetsAsync(_location.ApplicationDatabase, rename);

    // The production database while it still holds the planning, else null.
    private async Task<IDbConnectionFactory?> OldPlaceAsync()
        => await _location.ModeAsync() == PlantDataMode.Application ? null : _location.ProductionDatabase;

    // Kept for the callers that reset after a database switch: nothing cached.
    public void Reset() { }

    private static Task EnsureSchemaAsync() => Task.CompletedTask;

    // 0 = nothing shared yet.
    public async Task<int> GetVersionAsync()
    {
        await OffUiThread.Switch();
        await EnsureSchemaAsync();
        using var connection = (await _location.ReadTargetAsync()).CreateConnection();
        return await connection.ExecuteScalarAsync<int?>("SELECT Version FROM AppSharedSettings WHERE Id = 1") ?? 0;
    }

    public async Task<SharedSettingsRow?> GetAsync()
    {
        await OffUiThread.Switch();
        await EnsureSchemaAsync();
        using var connection = (await _location.ReadTargetAsync()).CreateConnection();
        return await connection.QuerySingleOrDefaultAsync<SharedSettingsRow>(
            "SELECT Version, Json, UpdatedAt, UpdatedBy FROM AppSharedSettings WHERE Id = 1");
    }

    // Saves over expectedVersion only: returns the new version, or null when
    // another PC saved in between (or created the first row at the same time).
    public Task<int?> SaveAsync(string json, int expectedVersion, string updatedBy)
        => SaveAsync(json, expectedVersion, updatedBy, null, Array.Empty<SharedChange>(), Array.Empty<TeamRename>());

    // The same, with what goes with it: one audit row per changed value
    // (author null = none) and the rows of the renamed teams. All or nothing:
    // one transaction in each database concerned. Two databases only while
    // PCs still run 2.0 (PlantDataLocation) and a team is renamed: the
    // second is put back if the first cannot follow.
    public async Task<int?> SaveAsync(string json, int expectedVersion, string updatedBy, ChangeAuthor? author,
        IReadOnlyList<SharedChange> changes, IReadOnlyList<TeamRename> renames)
    {
        await OffUiThread.Switch();
        var target = await _location.WriteTargetAsync();
        var appData = _location.ApplicationDatabase;
        var inProduction = !ReferenceEquals(target, appData);
        updatedBy = updatedBy.Length > 100 ? updatedBy[..100] : updatedBy;

        using var connection = target.CreateConnection();
        connection.Open();
        if (inProduction && target.Provider == DatabaseProvider.Sqlite)
            // A development copy made before the shared settings existed (a
            // 2.0 PC creates the table itself on site).
            await connection.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS AppSharedSettings (Id INTEGER PRIMARY KEY CHECK (Id = 1), Version INTEGER NOT NULL,
                Json TEXT NOT NULL, UpdatedAt TEXT NOT NULL, UpdatedBy TEXT NOT NULL)");
        using var transaction = connection.BeginTransaction();
        var before = inProduction ? await connection.QuerySingleOrDefaultAsync<string?>("SELECT Json FROM AppSharedSettings WHERE Id = 1", transaction: transaction) : null;
        if (await WriteRowAsync(connection, transaction, json, expectedVersion, updatedBy) is not int version)
            return null;

        if (!inProduction)
        {
            await TeamRenames.ApplyAsync(connection, transaction, target, renames, production: false);
            await AuditAsync(connection, transaction, author, changes);
            transaction.Commit();
            return version;
        }

        // To put back what this rename moves (not the rows already under the
        // new name) if the other database refuses.
        var moved = new List<(string Team, long[] Ids)>();
        if (renames.Count > 0 && await TeamRenames.ExistsAsync(connection, transaction, target, "PlanStopQualifications"))
            foreach (var r in renames)
                moved.Add((r.From, (await connection.QueryAsync<long>($"SELECT Id FROM PlanStopQualifications WHERE {TeamRenames.Same(target, "Team", "@team")}",
                    new { team = r.From }, transaction)).ToArray()));
        await TeamRenames.ApplyAsync(connection, transaction, target, renames, production: true);
        if (renames.Count == 0)
        {
            transaction.Commit();
            // The change stands; its audit rows go to the other database.
            if (author != null && changes.Count > 0)
                await AuditApartAsync(appData, author, changes);
            return version;
        }

        // Two databases cannot be committed as one: everything is written in
        // both before the first commit, so a refusal (locked row, missing
        // right) undoes both. Left: the second commit failing, the server cut
        // at that very moment. The first is then put back.
        using var app = appData.CreateConnection();
        app.Open();
        using var appTransaction = app.BeginTransaction();
        await TeamRenames.ApplyAsync(app, appTransaction, appData, renames, production: false);
        await AuditAsync(app, appTransaction, author, changes);
        transaction.Commit();
        try
        {
            appTransaction.Commit();
            return version;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Équipes renommées dans la base de production mais pas dans celle de l'application : {ex.Message}");
            await PutBackAsync(connection, before ?? json, version, updatedBy, moved, ex);
            throw new InvalidOperationException("la base de l'application a refusé l'opération, tout a été remis comme avant (" + ex.Message + ")", ex);
        }
    }

    // The settings and the stops of the production database as they were. The
    // version goes on: the PCs that already read the new names read these again.
    private static async Task PutBackAsync(IDbConnection connection, string json, int version, string updatedBy,
        IReadOnlyList<(string Team, long[] Ids)> moved, Exception cause)
    {
        try
        {
            using var transaction = connection.BeginTransaction();
            if (await WriteRowAsync(connection, transaction, json, version, updatedBy) == null)
                throw new InvalidOperationException("les paramètres ont changé entre-temps");
            foreach (var (team, ids) in moved)
                foreach (var some in ids.Chunk(500))
                    await connection.ExecuteAsync("UPDATE PlanStopQualifications SET Team = @team WHERE Id IN @some", new { team, some }, transaction);
            transaction.Commit();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Retour en arrière du renommage impossible : " + ex);
            throw new PartialRenameException(cause.Message, ex);
        }
    }

    // The new version, or null: another save came first.
    private static async Task<int?> WriteRowAsync(IDbConnection connection, IDbTransaction transaction, string json, int expectedVersion, string updatedBy)
    {
        var args = new { json, expectedVersion, updatedAt = DateTime.Now, updatedBy };
        if (expectedVersion > 0)
            return await connection.ExecuteAsync(
                @"UPDATE AppSharedSettings
                  SET Version = Version + 1, Json = @json, UpdatedAt = @updatedAt, UpdatedBy = @updatedBy
                  WHERE Id = 1 AND Version = @expectedVersion", args, transaction) == 1 ? expectedVersion + 1 : null;

        if (await CountAsync(connection, transaction) > 0)
            return null;
        try
        {
            await connection.ExecuteAsync(
                @"INSERT INTO AppSharedSettings (Id, Version, Json, UpdatedAt, UpdatedBy)
                  VALUES (1, 1, @json, @updatedAt, @updatedBy)", args, transaction);
            return 1;
        }
        catch (System.Data.Common.DbException)
        {
            // Lost the race on the primary key: someone else's settings came
            // first. Anything else (no INSERT right, ...) is a real error.
            if (await CountAsync(connection, transaction) > 0)
                return null;
            throw;
        }
    }

    private static Task<long> CountAsync(IDbConnection connection, IDbTransaction transaction)
        => connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM AppSharedSettings WHERE Id = 1", transaction: transaction);

    private static async Task AuditAsync(IDbConnection connection, IDbTransaction transaction, ChangeAuthor? author, IReadOnlyList<SharedChange> changes)
    {
        if (author == null)
            return;
        foreach (var c in changes)
            await AuditRows.WriteAsync(connection, transaction, author, AuditRows.ModuleParametres, AuditRows.SettingChanged, c.Label, c.Before, c.After);
    }

    private static async Task AuditApartAsync(IDbConnectionFactory appData, ChangeAuthor author, IReadOnlyList<SharedChange> changes)
    {
        try
        {
            using var connection = appData.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction();
            await AuditAsync(connection, transaction, author, changes);
            transaction.Commit();
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Journal d'audit non écrit (Paramètres, {author.Login}, {string.Join(" ; ", changes.Select(c => $"{c.Label} : {c.Before} → {c.After}"))}) : {ex.Message}");
        }
    }
}

// The production database has the new team names, the application database
// the old ones, and the first could not be put back.
public sealed class PartialRenameException(string cause, Exception inner) : Exception(
    "Renommage fait à moitié : les paramètres et les arrêts qualifiés ont le nouveau nom, mais pas les comptes, le personnel, les pointages et les déchets, "
    + "et le retour en arrière a échoué. Prévenez l'informatique avant de continuer. (" + cause + ")", inner);
