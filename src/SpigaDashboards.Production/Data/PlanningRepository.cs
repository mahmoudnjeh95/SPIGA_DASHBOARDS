using System.Data;
using Dapper;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace SpigaDashboards.App.Data;

// The Planification window's own tables (Plan*), in the application database
// (SPIGA Suivi Production, spiga_suivi) so every PC sees the same pannes and
// planning. Created by its migrations (Spiga.Data, version 4). The production
// database "stats" is only read, for the machines' sectors.
public class PlanningRepository
{
    // The application database: the audit trail, and the planning once the
    // switch is done.
    private readonly IDbConnectionFactory _connectionFactory;

    // stats while PCs still run 2.0 (PlantDataLocation), then spiga_suivi.
    private readonly PlantDataLocation _location;
    private readonly IDbConnectionFactory _live;

    // appData: the application database. live: the production database
    // ("stats", read only: the machines' sectors for the scope).
    // access: the machines the signed-in account may see and plan (SPIGA
    // Suivi Production). Not given = every machine (TRS reads, kiosk).
    public PlanningRepository(IDbConnectionFactory appData, IDbConnectionFactory live, MachineAccess? access = null)
    {
        _connectionFactory = appData;
        _location = new PlantDataLocation(appData, live);
        _live = live;
        Access = access ?? MachineAccess.Everything();
    }

    // Every read below leaves out the machines outside it; every write on one
    // of them (or on a row that belongs to one) is refused.
    public MachineAccess Access { get; }

    private Task<Func<string, bool>> AllowedAsync() => Access.FilterAsync(_live);

    private Task DemandAsync(string machineId) => Access.DemandAsync(_live, machineId);

    // An update: the row as stored must be in scope too (no moving another
    // machine's row into one's own).
    private async Task DemandStoredAsync(IDbConnection connection, IDbTransaction transaction, string table, int id)
    {
        if (!Access.IsRestricted || id == 0)
            return;
        var stored = await connection.ExecuteScalarAsync<string?>($"SELECT MachineId FROM {table} WHERE Id = @id", new { id }, transaction);
        if (stored != null)
            await DemandAsync(stored);
    }

    // Who plans, qualifies, validates: written in the audit trail with each
    // change (set by the page that opens the planning).
    public ChangeAuthor Author { get; set; } = ChangeAuthor.Kiosk;

    // One change of a planning row, with its audit row (the row before and
    // after, its author and PC), in one transaction: no change without its
    // trace. write returns the row's id. While the planning is still in
    // stats (PCs on 2.0), the audit row goes to spiga_suivi right after.
    private async Task<int> AuditedAsync(string table, int id, string label,
        Func<IDbConnection, IDbTransaction, Task<int>> write, bool delete = false)
    {
        await OffUiThread.Switch();
        var target = await _location.WriteTargetAsync();
        var sameDatabase = ReferenceEquals(target, _connectionFactory);
        using var connection = target.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var (rowId, audit) = await ChangeAsync(connection, transaction, table, id, label, write, delete, sameDatabase);
        transaction.Commit();
        ProductionRepository.ForgetLive();
        await AuditApartAsync(new[] { audit });
        return rowId;
    }

    // One row changed inside a transaction, with its audit row; the audit row
    // is returned when it has to be written apart (planning still in stats).
    private async Task<(int Id, PendingAudit? Audit)> ChangeAsync(IDbConnection connection, IDbTransaction transaction, string table, int id, string label,
        Func<IDbConnection, IDbTransaction, Task<int>> write, bool delete, bool sameDatabase)
    {
        await DemandStoredAsync(connection, transaction, table, id);
        var before = id == 0 ? null : await DescribeAsync(connection, transaction, table, id);
        var rowId = await write(connection, transaction);
        var after = delete ? null : await DescribeAsync(connection, transaction, table, rowId);
        if (before == after)
            return (rowId, null);
        var action = (before, after) switch
        {
            (null, _) => $"{label} : création",
            (_, null) => $"{label} : suppression",
            _ when after!.Contains("Statut : réalisé") && !before!.Contains("Statut : réalisé") => $"{label} : réalisé / validé",
            _ when after!.Contains("Statut : annulé") && !before!.Contains("Statut : annulé") => $"{label} : annulation",
            _ => $"{label} : modification",
        };
        var audit = new PendingAudit(action, $"{label} n°{rowId}", before, after);
        if (!sameDatabase)
            return (rowId, audit);
        await AuditRows.WriteAsync(connection, transaction, Author, AuditRows.ModuleMaintenance, audit.Action, audit.Target, before, after);
        return (rowId, null);
    }

    private sealed record PendingAudit(string Action, string Target, string? Before, string? After);

    private async Task AuditApartAsync(IEnumerable<PendingAudit?> audits)
    {
        foreach (var audit in audits)
            if (audit != null)
                await AuditRows.WriteApartAsync(_connectionFactory, Author, AuditRows.ModuleMaintenance, audit.Action, audit.Target, audit.Before, audit.After);
    }

    // "Machine : PC01 · Tâche : Graissage · Début : 17/11/2026 06:00 · Statut : planifié..."
    private static async Task<string?> DescribeAsync(IDbConnection connection, IDbTransaction transaction, string table, int id)
    {
        var row = (IDictionary<string, object?>?)await connection.QueryFirstOrDefaultAsync($"SELECT * FROM {table} WHERE Id = @id", new { id }, transaction);
        if (row == null)
            return null;
        static string Text(string column, object? value) => (column, value) switch
        {
            (_, null) => "",
            ("Status", _) => Convert.ToInt32(value) switch { 0 => "planifié", 1 => "réalisé", _ => "annulé" },
            (_, DateTime d) => Date(d),
            (_, string text) when DateColumns.Contains(column) && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d) => Date(d),
            (_, bool b) => b ? "oui" : "non",
            ("IsActive" or "IsManual", _) => Convert.ToInt64(value) != 0 ? "oui" : "non",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.GetCultureInfo("fr-FR")) ?? "",
        };
        return string.Join(" · ", row.Where(kv => kv.Key != "Id")
            .Select(kv => (Label: ColumnLabel(kv.Key), Value: Text(kv.Key, kv.Value)))
            .Where(c => c.Value.Length > 0)
            .Select(c => $"{c.Label} : {c.Value}"));
    }

    private static string Date(DateTime d) => d.ToString(d.TimeOfDay == TimeSpan.Zero ? "dd/MM/yyyy" : "dd/MM/yyyy HH:mm");

    private static readonly HashSet<string> DateColumns = new()
    {
        "PlannedStart", "PlannedEnd", "DoneAt", "LastDoneAt", "StopStart", "StopEnd", "ExpectedEnd", "ShiftDate", "CreatedAt",
    };

    private static string ColumnLabel(string column) => column switch
    {
        "MachineId" => "Machine",
        "OrderNo" => "N°",
        "Product" => "Produit",
        "TargetWeightGrams" => "Poids cible (g)",
        "QuantityBags" => "Sacs",
        "PlannedStart" => "Début",
        "PlannedEnd" => "Fin",
        "Status" => "Statut",
        "Comment" => "Commentaire",
        "Task" => "Tâche",
        "DurationMinutes" => "Durée (min)",
        "DoneAt" => "Réalisé le",
        "Technician" => "Technicien",
        "PlanId" => "Plan",
        "Kind" => "Type",
        "IntervalDays" => "Tous les (jours)",
        "IntervalBags" => "Tous les (sacs)",
        "LastDoneAt" => "Dernière réalisation",
        "IsActive" => "Actif",
        "StopStart" => "Arrêt du",
        "StopEnd" => "au",
        "ExpectedEnd" => "Retour prévu",
        "ShiftDate" => "Jour de poste",
        "ShiftId" => "Poste",
        "Team" => "Équipe",
        "CauseCode" => "Cause",
        "Component" => "Organe",
        "IsManual" => "Saisi à la main",
        "CreatedAt" => "Créé le",
        _ => column,
    };

    private bool IsSqlServer => _connectionFactory.Provider == DatabaseProvider.SqlServer;

    private string IdentitySelect => IsSqlServer ? "SELECT CAST(SCOPE_IDENTITY() AS INT)" : "SELECT last_insert_rowid()";

    // The tables come from the application database's migrations, run at
    // start-up: nothing to create here any more.
    public Task EnsureSchemaAsync() => Task.CompletedTask;

    // Reads: stats until the switch is done. The two databases are on the same
    // kind of server (SQLite on a dev PC, SQL Server on site).
    private async Task<IDbConnection> OpenAsync() => (await _location.ReadTargetAsync()).CreateConnection();

    // ---- Stop qualifications ----

    // Stops that started in [from, to).
    public async Task<List<StopQualification>> GetQualificationsAsync(DateTime from, DateTime to)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var allowed = await AllowedAsync();
        return (await QueryQualificationsAsync(connection, from, to)).Where(q => allowed(q.MachineId)).ToList();
    }

    // Same, for the Arrets window (kept for its callers).
    public async Task<List<StopQualification>> FindQualificationsAsync(DateTime from, DateTime to)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var allowed = await AllowedAsync();
        return (await QueryQualificationsAsync(connection, from, to)).Where(q => allowed(q.MachineId)).ToList();
    }

    private const string QualificationColumns = @"SELECT Id, MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode, Component,
                     Technician, Comment, IsManual, CreatedAt, ExpectedEnd
              FROM PlanStopQualifications ";

    private static async Task<List<StopQualification>> QueryQualificationsAsync(IDbConnection connection, DateTime from, DateTime to)
        => Read(await connection.QueryAsync<StopQualification>(QualificationColumns + "WHERE StopStart >= @from AND StopStart < @to", new { from, to }));

    private static List<StopQualification> Read(IEnumerable<StopQualification> rows)
    {
        // Rows saved before v1.5.9 spelled the no-team value without the accent.
        var list = rows.OrderBy(q => q.StopStart).ToList();
        foreach (var q in list)
        {
            if (q.Team == "Sans equipe")
                q.Team = TeamScheduleService.NoTeam;
            q.AsRead = q.Copy();
        }
        return list;
    }

    public Task SaveQualificationAsync(StopQualification q)
        => WriteQualificationsAsync(new[] { q }, Array.Empty<StopQualification>());

    public Task DeleteQualificationAsync(int id)
        => AuditedAsync("PlanStopQualifications", id, "Qualification d'arrêt", (connection, transaction) => DeleteRowAsync(connection, transaction, id), delete: true);

    private static async Task<int> DeleteRowAsync(IDbConnection connection, IDbTransaction transaction, int id)
    {
        await connection.ExecuteAsync("DELETE FROM PlanStopQualifications WHERE Id = @id", new { id }, transaction);
        return id;
    }

    // Causes saved (Id 0: new) and removed together: all of them, or none
    // when one clashes with what somebody else did since they were read
    // (QualificationClashException). A new cause must find no other one at
    // that time on its line; one changed or removed must still be as it was
    // read. Looked at inside the transaction, one writer at a time: two
    // saves at the same instant cannot both find the place free.
    // mustExist: a cause to remove that is gone already is a clash too.
    // refused: the slots that must not give the removed causes again,
    // written with the removal (CalendarRefusal).
    public async Task WriteQualificationsAsync(IReadOnlyList<StopQualification> save, IReadOnlyList<StopQualification> remove, bool mustExist = false,
        IReadOnlyList<CalendarRefusal>? refused = null)
    {
        await OffUiThread.Switch();
        foreach (var machineId in save.Concat(remove).Select(q => q.MachineId).Distinct())
            await DemandAsync(machineId);
        var target = await _location.WriteTargetAsync();
        var sameDatabase = ReferenceEquals(target, _connectionFactory);
        var written = new List<(StopQualification Row, StopQualification Stored)>();
        var audits = new List<PendingAudit?>();
        List<QualificationClash> clashes;
        using (var connection = target.CreateConnection())
        {
            connection.Open();
            // SQLite: BEGIN IMMEDIATE, the only writer until the commit.
            using var transaction = connection.BeginTransaction();
            // SQL Server: the table is held until the commit, for the few
            // milliseconds of the check and the write. A lock on the rows
            // found would hold nothing when none is found yet.
            if (target.Provider == DatabaseProvider.SqlServer)
                await connection.ExecuteAsync("SELECT TOP (1) Id FROM PlanStopQualifications WITH (TABLOCKX, HOLDLOCK)", transaction: transaction);

            var plan = await CheckAsync(connection, transaction, save, remove, mustExist);
            clashes = plan.Clashes;
            if (clashes.Count == 0)
            {
                const string label = "Qualification d'arrêt";
                foreach (var q in plan.Remove)
                    audits.Add((await ChangeAsync(connection, transaction, "PlanStopQualifications", q.Id, label,
                        (c, t) => DeleteRowAsync(c, t, q.Id), delete: true, sameDatabase)).Audit);
                foreach (var (q, start, end) in plan.Save)
                {
                    var row = q.Copy();
                    (row.StopStart, row.StopEnd) = (start, end);
                    if (row.Id == 0)
                        row.CreatedAt = DateTime.Now;
                    var (id, audit) = await ChangeAsync(connection, transaction, "PlanStopQualifications", row.Id, label,
                        (c, t) => WriteRowAsync(c, t, row), delete: false, sameDatabase);
                    audits.Add(audit);
                    // As the database keeps it (SQL Server rounds to the second).
                    written.Add((q, (await StoredAsync(connection, transaction, id))!));
                }
                if (sameDatabase && refused != null)
                    await RefuseAsync(connection, transaction, refused);
                transaction.Commit();
                ProductionRepository.ForgetLive();
            }
        }
        if (clashes.Count > 0)
            throw new QualificationClashException(await WithAuthorsAsync(clashes));
        foreach (var (q, stored) in written)
        {
            (q.Id, q.StopStart, q.StopEnd, q.CreatedAt) = (stored.Id, stored.StopStart, stored.StopEnd, stored.CreatedAt);
            q.AsRead = stored;
        }
        await AuditApartAsync(audits);
        if (!sameDatabase && refused is { Count: > 0 })
        {
            using var connection = _connectionFactory.CreateConnection();
            await RefuseAsync(connection, null, refused);
        }
    }

    private async Task RefuseAsync(IDbConnection connection, IDbTransaction? transaction, IReadOnlyList<CalendarRefusal> refused)
    {
        foreach (var r in refused)
            await connection.ExecuteAsync(
                @"INSERT INTO PlanCalendarRefusals (MachineId, StopStart, StopEnd, SlotId, RefusedAt, RefusedBy)
                  SELECT @MachineId, @StopStart, @StopEnd, @SlotId, @now, @by
                  WHERE NOT EXISTS (SELECT 1 FROM PlanCalendarRefusals WHERE MachineId = @MachineId AND StopStart = @StopStart AND SlotId = @SlotId)",
                new { r.MachineId, r.StopStart, r.StopEnd, r.SlotId, now = DateTime.Now, by = Author.Login }, transaction);
    }

    // The stops of [from, to) that a slot no longer explains by itself.
    // Always in the application database, even while the planning is still
    // in stats: PCs on 2.0 do not know this table.
    public async Task<List<CalendarRefusal>> GetRefusalsAsync(DateTime from, DateTime to)
    {
        await OffUiThread.Switch();
        var allowed = await AllowedAsync();
        using var connection = _connectionFactory.CreateConnection();
        return (await connection.QueryAsync<CalendarRefusal>(
                "SELECT MachineId, StopStart, StopEnd, SlotId FROM PlanCalendarRefusals WHERE StopStart >= @from AND StopStart < @to",
                new { from = from.AddHours(-1), to = to.AddHours(1) }))
            .Where(r => allowed(r.MachineId)).ToList();
    }

    private async Task<int> WriteRowAsync(IDbConnection connection, IDbTransaction transaction, StopQualification q)
    {
        if (q.Id == 0)
            return await connection.ExecuteScalarAsync<int>(
                @"INSERT INTO PlanStopQualifications (MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode,
                      Component, Technician, Comment, IsManual, CreatedAt, ExpectedEnd)
                  VALUES (@MachineId, @StopStart, @StopEnd, @ShiftDate, @ShiftId, @Team, @CauseCode,
                      @Component, @Technician, @Comment, @IsManual, @CreatedAt, @ExpectedEnd); " + IdentitySelect, q, transaction);
        await connection.ExecuteAsync(
            @"UPDATE PlanStopQualifications SET StopStart = @StopStart, StopEnd = @StopEnd, CauseCode = @CauseCode,
                  Component = @Component, Technician = @Technician, Comment = @Comment, ExpectedEnd = @ExpectedEnd
              WHERE Id = @Id", q, transaction);
        return q.Id;
    }

    private static async Task<StopQualification?> StoredAsync(IDbConnection connection, IDbTransaction transaction, int id)
        => Read(await connection.QueryAsync<StopQualification>(QualificationColumns + "WHERE Id = @id", new { id }, transaction)).FirstOrDefault();

    private sealed record WritePlan(List<(StopQualification Row, DateTime Start, DateTime End)> Save, List<StopQualification> Remove, List<QualificationClash> Clashes);

    // The rows given are not changed: a refused save leaves them as they are.
    private static async Task<WritePlan> CheckAsync(IDbConnection connection, IDbTransaction transaction,
        IReadOnlyList<StopQualification> save, IReadOnlyList<StopQualification> remove, bool mustExist)
    {
        var plan = new WritePlan(new(), new(), new());
        var own = save.Concat(remove).Select(q => q.Id).Where(id => id != 0).ToHashSet();

        // The causes of the line at that time, those this save replaces left out.
        async Task<List<StopQualification>> AtAsync(StopQualification q, DateTime end)
            => Read(await connection.QueryAsync<StopQualification>(QualificationColumns
                    + "WHERE MachineId = @MachineId AND (StopStart < @end AND StopEnd > @StopStart OR StopStart = @StopStart)",
                    new { q.MachineId, q.StopStart, end }, transaction))
                .Where(o => !own.Contains(o.Id)).ToList();

        foreach (var q in remove)
        {
            if (await StoredAsync(connection, transaction, q.Id) is { } stored)
            {
                if (q.AsRead == null || stored.SaysTheSameAs(q.AsRead))
                    plan.Remove.Add(q);
                else
                    plan.Clashes.Add(new(q, stored));
            }
            // Gone already: done, unless another cause took its place.
            else
            {
                var there = await AtAsync(q, q.StopEnd);
                plan.Clashes.AddRange(there.Count == 0 && mustExist ? new[] { new QualificationClash(q, null) } : there.Select(o => new QualificationClash(q, o)));
            }
        }

        foreach (var q in save)
        {
            var (start, end) = (q.StopStart, q.StopEnd);
            if (q.Id != 0)
            {
                var stored = await StoredAsync(connection, transaction, q.Id);
                if (stored == null || q.AsRead != null && !stored.SaysTheSameAs(q.AsRead))
                {
                    var there = stored != null ? new List<StopQualification> { stored } : await AtAsync(q, end);
                    plan.Clashes.AddRange(there.Count > 0 ? there.Select(o => new QualificationClash(q, o)) : new[] { new QualificationClash(q, null) });
                    continue;
                }
                // The stop went on since it was read: its later end stays. Nor
                // does it grow over a cause given meanwhile.
                if (q.AsRead != null && stored.StopEnd > q.AsRead.StopEnd && stored.StopEnd > end
                    || end > stored.StopEnd && (await AtAsync(q, end)).Any(o => o.StopStart >= stored.StopEnd))
                    end = stored.StopEnd;
            }
            else
            {
                foreach (var o in await AtAsync(q, end))
                {
                    var common = ((o.StopEnd < end ? o.StopEnd : end) - (o.StopStart > start ? o.StopStart : start)).TotalMinutes;
                    // Side by side, their common edge read again a little apart:
                    // two stops, not one with two causes.
                    var edge = common < 1 / 60.0 && o.StopStart != start
                        || !q.IsManual && common <= StopMatching.ToleranceMinutes && common < 0.5 * Math.Min(o.Minutes, (end - start).TotalMinutes);
                    if (!edge)
                        plan.Clashes.Add(new(q, o));
                    else if (o.StopStart < start)
                        start = o.StopEnd;
                    else
                        end = o.StopStart;
                }
            }
            plan.Save.Add((q, start, end));
        }
        return plan;
    }

    // Who gave (or took off) each of these causes, from the audit trail. The
    // automatic follow-up only moves the end of a cause someone gave.
    private async Task<List<QualificationClash>> WithAuthorsAsync(List<QualificationClash> clashes)
    {
        try
        {
            var ids = clashes.Select(c => (c.Stored ?? c.Wanted).Id).Distinct().ToList();
            var authors = await CauseAuthorsAsync(ids, clashes.Min(c => (c.Stored ?? c.Wanted).CreatedAt));
            return clashes.Select(c => authors.TryGetValue((c.Stored ?? c.Wanted).Id, out var a) ? c with { By = a.Name, At = a.At } : c).ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Auteur d'une cause illisible dans le journal : " + ex.Message);
            return clashes;
        }
    }

    // The last person who wrote each cause, and when. since: when the oldest
    // of them was created.
    public async Task<Dictionary<int, (string Name, DateTime At)>> CauseAuthorsAsync(IReadOnlyCollection<int> ids, DateTime since)
    {
        await OffUiThread.Switch();
        using var connection = _connectionFactory.CreateConnection();
        var rows = (await connection.QueryAsync<(string Target, string Login, string Name, DateTime At)>(
            "SELECT Target, UserLogin, Details, At FROM AuditLog WHERE At >= @since AND Module = @module AND Target IN @targets ORDER BY Id",
            new { since = since.AddMinutes(-1), module = AuditRows.ModuleMaintenance, targets = ids.Select(id => $"Qualification d'arrêt n°{id}").ToList() })).ToList();
        var authors = new Dictionary<int, (string, DateTime)>();
        foreach (var id in ids)
        {
            var trail = rows.Where(r => r.Target == $"Qualification d'arrêt n°{id}").ToList();
            var last = trail.LastOrDefault(r => r.Login != AutomaticLogin);
            if (last.Target == null)
                last = trail.LastOrDefault();
            if (last.Target != null)
                authors[id] = (string.IsNullOrWhiteSpace(last.Name) ? last.Login : last.Name, last.At);
        }
        return authors;
    }

    // Author of the causes given by the application itself.
    public const string AutomaticLogin = "automatique";

    public async Task<List<string>> GetDistinctAsync(string column)
    {
        await OffUiThread.Switch();
        // Column names come from code only (Component / Technician).
        using var connection = await OpenAsync();
        var allowed = await AllowedAsync();
        var rows = await connection.QueryAsync<(string MachineId, string Value)>(
            $"SELECT DISTINCT MachineId, {column} AS Value FROM PlanStopQualifications WHERE {column} IS NOT NULL");
        return rows.Where(r => allowed(r.MachineId) && !string.IsNullOrWhiteSpace(r.Value)).Select(r => r.Value).Distinct().ToList();
    }

    // ---- Maintenance plans and events ----

    public async Task<List<MaintenancePlan>> GetPlansAsync()
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var allowed = await AllowedAsync();
        return (await connection.QueryAsync<MaintenancePlan>(
            @"SELECT Id, MachineId, Task, Kind, IntervalDays, IntervalBags, DurationMinutes, LastDoneAt, IsActive
              FROM PlanMaintenancePlans WHERE IsActive = 1")).Where(p => allowed(p.MachineId)).ToList();
    }

    public async Task SavePlanAsync(MaintenancePlan p)
    {
        await OffUiThread.Switch();
        await DemandAsync(p.MachineId);
        p.Id = await AuditedAsync("PlanMaintenancePlans", p.Id, "Plan de maintenance", async (connection, transaction) =>
        {
            if (p.Id == 0)
                return await connection.ExecuteScalarAsync<int>(
                    @"INSERT INTO PlanMaintenancePlans (MachineId, Task, Kind, IntervalDays, IntervalBags, DurationMinutes, LastDoneAt, IsActive)
                      VALUES (@MachineId, @Task, @Kind, @IntervalDays, @IntervalBags, @DurationMinutes, @LastDoneAt, @IsActive); " + IdentitySelect, p, transaction);
            await connection.ExecuteAsync(
                @"UPDATE PlanMaintenancePlans SET MachineId = @MachineId, Task = @Task, Kind = @Kind, IntervalDays = @IntervalDays,
                      IntervalBags = @IntervalBags, DurationMinutes = @DurationMinutes, LastDoneAt = @LastDoneAt, IsActive = @IsActive
                  WHERE Id = @Id", p, transaction);
            return p.Id;
        });
    }

    // A maintenance can last several days: one started this long before a
    // range still counts in it (board, and the TRS required time).
    private const int EventLookbackDays = 60;

    public async Task<List<MaintenanceEvent>> GetEventsAsync(DateTime from, DateTime to)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var rows = await connection.QueryAsync<MaintenanceEvent>(
            @"SELECT Id, PlanId, Kind, MachineId, Task, PlannedStart, DurationMinutes, Status, DoneAt, Technician, Comment
              FROM PlanMaintenanceEvents WHERE PlannedStart >= @from AND PlannedStart < @to AND Status <> 2",
            new { from = from.AddDays(-EventLookbackDays), to });
        var allowed = await AllowedAsync();
        return rows.Where(e => allowed(e.MachineId) && (e.PlannedStart >= from || e.ActualEnd > from)).ToList();
    }

    // Planned slots of a plan that aren't done yet (to avoid planning it twice).
    public async Task<List<MaintenanceEvent>> GetOpenEventsAsync()
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var allowed = await AllowedAsync();
        return (await connection.QueryAsync<MaintenanceEvent>(
            @"SELECT Id, PlanId, Kind, MachineId, Task, PlannedStart, DurationMinutes, Status, DoneAt, Technician, Comment
              FROM PlanMaintenanceEvents WHERE Status = 0")).Where(e => allowed(e.MachineId)).ToList();
    }

    public async Task SaveEventAsync(MaintenanceEvent e)
    {
        await OffUiThread.Switch();
        await DemandAsync(e.MachineId);
        var label = e.IsStop ? "Arrêt planifié" : "Intervention de maintenance";
        e.Id = await AuditedAsync("PlanMaintenanceEvents", e.Id, label, async (connection, transaction) =>
        {
            if (e.Id == 0)
                return await connection.ExecuteScalarAsync<int>(
                    @"INSERT INTO PlanMaintenanceEvents (PlanId, Kind, MachineId, Task, PlannedStart, DurationMinutes, Status, DoneAt, Technician, Comment)
                      VALUES (@PlanId, @Kind, @MachineId, @Task, @PlannedStart, @DurationMinutes, @Status, @DoneAt, @Technician, @Comment); " + IdentitySelect, e, transaction);
            await connection.ExecuteAsync(
                @"UPDATE PlanMaintenanceEvents SET Kind = @Kind, MachineId = @MachineId, Task = @Task, PlannedStart = @PlannedStart,
                      DurationMinutes = @DurationMinutes, Status = @Status, DoneAt = @DoneAt, Technician = @Technician, Comment = @Comment
                  WHERE Id = @Id", e, transaction);
            return e.Id;
        });
    }

    // Maintenance slots and planned stops running at `time` (not done, not
    // cancelled), for the slides.
    public async Task<List<MaintenanceEvent>> FindActiveSlotsAsync(DateTime time)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var rows = await connection.QueryAsync<MaintenanceEvent>(
            @"SELECT Id, Kind, MachineId, Task, PlannedStart, DurationMinutes, Status
               FROM PlanMaintenanceEvents WHERE PlannedStart >= @early AND PlannedStart <= @time AND Status = 0",
            new { early = time.AddDays(-EventLookbackDays), time });
        var allowed = await AllowedAsync();
        return rows.Where(e => allowed(e.MachineId) && e.IsActiveAt(time)).ToList();
    }

    // ---- Planned stops, for the TRS ----

    // Time each line was planned to stand still in [from, to): maintenance
    // slots and planned stops (planned or done, not cancelled) and stops qualified with a
    // "Planifié" cause (Maintenance préventive, Pas de production prévue).
    // Read by the KPI queries (which carry on without it if it fails).
    public async Task<List<(string MachineId, DateTime Start, DateTime End)>> GetPlannedStopWindowsAsync(DateTime from, DateTime to)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();

        var planned = StopCauses.All.Where(c => c.Family == CauseFamily.Planifie).Select(c => c.Code).ToList();
        var events = await connection.QueryAsync<MaintenanceEvent>(
            @"SELECT MachineId, PlannedStart, DurationMinutes, Status, DoneAt FROM PlanMaintenanceEvents
              WHERE PlannedStart >= @early AND PlannedStart < @to AND Status <> 2",
            new { early = from.AddDays(-EventLookbackDays), to });
        // A planned stop still going on reaches its expected return: only the
        // minutes the line actually stood still are taken out of the TRS, so
        // a line back early counts normally. Its pieces in later postes start
        // up to the stop's length later: look back as far as a stop goes.
        var stops = await connection.QueryAsync<StopQualification>(
            @"SELECT MachineId, StopStart, StopEnd, ExpectedEnd FROM PlanStopQualifications
              WHERE StopStart >= @early AND StopStart < @to AND CauseCode IN @planned",
            new { early = from.AddDays(-15), to, planned });

        var allowed = await AllowedAsync();
        return events.Select(e => (e.MachineId, e.PlannedStart, e.ActualEnd))
            .Concat(stops.Select(q => (q.MachineId, q.StopStart, q.ExpectedEnd is { } e && e > q.StopEnd ? e : q.StopEnd)))
            .Where(w => allowed(w.MachineId) && w.Item3 > from && w.Item2 < to && w.Item3 > w.Item2)
            .ToList();
    }

    // ---- Production orders ----

    public async Task<List<ProductionOrder>> GetOrdersAsync(DateTime from, DateTime to)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        var allowed = await AllowedAsync();
        return (await connection.QueryAsync<ProductionOrder>(
            @"SELECT Id, OrderNo, MachineId, Product, TargetWeightGrams, QuantityBags, PlannedStart, PlannedEnd, Status, Comment
              FROM PlanProductionOrders WHERE PlannedStart < @to AND PlannedEnd > @from AND Status <> 2",
            new { from, to })).Where(o => allowed(o.MachineId)).OrderBy(o => o.PlannedStart).ToList();
    }

    // The next free number of the year, OF-yyyy-nnnn: one more than the
    // highest given (every order of the plant, whatever the scope). Only a
    // proposal: SaveOrderAsync takes the next one again if another PC used
    // it meanwhile (the number is unique in the database).
    public async Task<string> NextOrderNoAsync(DateTime? at = null)
    {
        await OffUiThread.Switch();
        using var connection = await OpenAsync();
        return await NextOrderNoAsync(connection, null, at ?? DateTime.Now);
    }

    private static async Task<string> NextOrderNoAsync(IDbConnection connection, IDbTransaction? transaction, DateTime at)
    {
        var prefix = $"OF-{at:yyyy}-";
        var numbers = await connection.QueryAsync<string>(
            "SELECT OrderNo FROM PlanProductionOrders WHERE OrderNo LIKE @pattern", new { pattern = prefix + "%" }, transaction);
        var highest = numbers
            .Select(n => n[prefix.Length..].Split('-')[0])
            .Select(n => int.TryParse(n, out var value) ? value : 0)
            .DefaultIfEmpty(0)
            .Max();
        return $"{prefix}{highest + 1:0000}";
    }

    private static readonly System.Text.RegularExpressions.Regex AutoNumber = new(@"^OF-\d{4}-\d{4,}$");

    // A new order with a proposed number (OF-yyyy-nnnn) taken meanwhile by
    // another PC gets the next free one (o.OrderNo tells which). A number
    // typed by hand that is already used is refused.
    public async Task SaveOrderAsync(ProductionOrder o)
    {
        await OffUiThread.Switch();
        await DemandAsync(o.MachineId);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                o.Id = await AuditedAsync("PlanProductionOrders", o.Id, "Ordre de fabrication", async (connection, transaction) =>
                {
                    if (o.Id == 0)
                        return await connection.ExecuteScalarAsync<int>(
                            @"INSERT INTO PlanProductionOrders (OrderNo, MachineId, Product, TargetWeightGrams, QuantityBags, PlannedStart, PlannedEnd, Status, Comment)
                              VALUES (@OrderNo, @MachineId, @Product, @TargetWeightGrams, @QuantityBags, @PlannedStart, @PlannedEnd, @Status, @Comment); " + IdentitySelect,
                            o, transaction);
                    await connection.ExecuteAsync(
                        @"UPDATE PlanProductionOrders SET OrderNo = @OrderNo, MachineId = @MachineId, Product = @Product,
                              TargetWeightGrams = @TargetWeightGrams, QuantityBags = @QuantityBags, PlannedStart = @PlannedStart,
                              PlannedEnd = @PlannedEnd, Status = @Status, Comment = @Comment
                          WHERE Id = @Id", o, transaction);
                    return o.Id;
                });
                return;
            }
            catch (Exception ex) when (IsDuplicate(ex))
            {
                if (o.Id != 0 || !AutoNumber.IsMatch(o.OrderNo) || attempt >= 5)
                    throw new InvalidOperationException($"Le numéro d'ordre {o.OrderNo} est déjà utilisé : choisissez-en un autre.", ex);
                o.OrderNo = await NextOrderNoAsync(DateTime.Now);
            }
        }
    }

    // A unique key refused the row (SQL Server 2627 / 2601, SQLite 19).
    private static bool IsDuplicate(Exception ex) => ex switch
    {
        Microsoft.Data.SqlClient.SqlException sql => sql.Number is 2627 or 2601,
        Microsoft.Data.Sqlite.SqliteException lite => lite.SqliteErrorCode == 19 && lite.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
}
