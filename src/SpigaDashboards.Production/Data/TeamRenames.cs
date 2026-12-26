using System.Data;
using Dapper;
using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Data;

// A team given another name in Paramètres > Équipes.
public sealed record TeamRename(string From, string To);

// Rows that name a team, by what they are for the user (« 6 comptes »).
public sealed record TeamUse(string Singular, string Plural, long Count);

// The name of the team is what accounts, postings, sheets, waste entries and
// qualified stops keep. When a team is renamed, all of them follow in the
// same operation as the setting, or the team would lose its data. Texts of
// the past (audit trail, history of the entries and of the sheets) stay as
// they were written.
public static class TeamRenames
{
    // Every column holding a team, of the application database. A migration
    // that adds one must add it here (TeamRenameTests reads the schema).
    public static readonly (string Table, string Column)[] ApplicationColumns =
    {
        ("UserRoles", "ScopeTeam"),
        ("StaffPostings", "Team"),
        ("AttendanceSheets", "Team"),
        ("AttendanceLines", "HomeTeam"),
        ("AttendancePermutations", "TeamA"),
        ("AttendancePermutations", "TeamB"),
        ("WasteEntries", "Team"),
        ("PlanStopQualifications", "Team"),
    };

    // While PCs still run 2.0, the qualified stops are in the production
    // database (PlantDataLocation).
    public static readonly (string Table, string Column)[] ProductionColumns = { ("PlanStopQualifications", "Team") };

    // Accounts compare team names without case: so does the rename.
    internal static string Same(IDbConnectionFactory f, string column, string arg)
        => f.Provider == DatabaseProvider.SqlServer ? $"{column} = {arg}" : $"{column} = {arg} COLLATE NOCASE";

    // How many rows were changed.
    public static async Task<int> ApplyAsync(IDbConnection connection, IDbTransaction transaction, IDbConnectionFactory factory,
        IReadOnlyList<TeamRename> renames, bool production)
    {
        var rows = 0;
        foreach (var (table, column) in production ? ProductionColumns : ApplicationColumns)
        {
            if (production && !await ExistsAsync(connection, transaction, factory, table))
                continue;
            foreach (var r in renames)
                rows += await connection.ExecuteAsync($"UPDATE {table} SET {column} = @to WHERE {Same(factory, column, "@from")}",
                    new { from = r.From, to = r.To }, transaction);
        }
        return rows;
    }

    // What carries this name today, for the confirmation.
    public static async Task<IReadOnlyList<TeamUse>> CountAsync(IDbConnectionFactory appData, IDbConnectionFactory? production, string team)
    {
        await OffUiThread.Switch();
        using var app = appData.CreateConnection();
        Task<long> Count(string sql) => app.ExecuteScalarAsync<long>(sql, new { team });
        string Is(string column) => Same(appData, column, "@team");
        var stops = await Count($"SELECT COUNT(*) FROM PlanStopQualifications WHERE {Is("Team")}");
        if (production != null)
        {
            using var live = production.CreateConnection();
            if (await ExistsAsync(live, null, production, "PlanStopQualifications"))
                stops += await live.ExecuteScalarAsync<long>(
                    $"SELECT COUNT(*) FROM PlanStopQualifications WHERE {Same(production, "Team", "@team")}", new { team });
        }
        return new List<TeamUse>
        {
            new("compte", "comptes", await Count($"SELECT COUNT(DISTINCT UserId) FROM UserRoles WHERE {Is("ScopeTeam")}")),
            new("employé", "employés", await Count($"SELECT COUNT(DISTINCT EmployeeId) FROM StaffPostings WHERE {Is("Team")}")),
            new("feuille de pointage", "feuilles de pointage", await Count($"SELECT COUNT(*) FROM AttendanceSheets WHERE {Is("Team")}")),
            new("ligne de pointage", "lignes de pointage", await Count($"SELECT COUNT(*) FROM AttendanceLines WHERE {Is("HomeTeam")}")),
            new("permutation", "permutations", await Count($"SELECT COUNT(*) FROM AttendancePermutations WHERE {Is("TeamA")} OR {Is("TeamB")}")),
            new("saisie de déchets", "saisies de déchets", await Count($"SELECT COUNT(*) FROM WasteEntries WHERE {Is("Team")}")),
            new("arrêt qualifié", "arrêts qualifiés", stops),
        }.Where(u => u.Count > 0).ToList();
    }

    // Postes with a sheet under both names: only one can carry the new one.
    public static async Task<long> ClashingSheetsAsync(IDbConnectionFactory appData, TeamRename rename)
    {
        await OffUiThread.Switch();
        if (string.Equals(rename.From, rename.To, StringComparison.OrdinalIgnoreCase))
            return 0;
        using var app = appData.CreateConnection();
        return await app.ExecuteScalarAsync<long>(
            $@"SELECT COUNT(*) FROM AttendanceSheets a JOIN AttendanceSheets b ON b.ProductionDate = a.ProductionDate AND b.ShiftId = a.ShiftId
               WHERE {Same(appData, "a.Team", "@from")} AND {Same(appData, "b.Team", "@to")}", new { from = rename.From, to = rename.To });
    }

    internal static async Task<bool> ExistsAsync(IDbConnection connection, IDbTransaction? transaction, IDbConnectionFactory factory, string table)
        => await connection.ExecuteScalarAsync<long>(factory.Provider == DatabaseProvider.SqlServer
            ? "SELECT CASE WHEN OBJECT_ID('dbo.' + @table) IS NULL THEN 0 ELSE 1 END"
            : "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }, transaction) > 0;
}
