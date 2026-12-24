using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Spiga.Core.Security;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels;

namespace Spiga.Tests;

// Runs only where Python is installed (it is on the build machines): the
// demo data is made by database/seed.py.
public sealed class PythonFactAttribute : FactAttribute
{
    public PythonFactAttribute()
    {
        if (SeedData.Python == null)
            Skip = "Python is not installed: database/seed.py cannot run.";
    }
}

// The two databases of « python database/seed.py », made once for the class.
public sealed class SeedData : IDisposable
{
    public static readonly string? Python = new[] { "python3", "python", "py" }.FirstOrDefault(Works);

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"spiga-seed-{Guid.NewGuid():N}");
    public string ProductionFile => Path.Combine(Folder, "spiga_dashboards.db");
    public string ApplicationFile => Path.Combine(Folder, "spiga_suivi.db");
    public string Output { get; } = "";

    public SeedData()
    {
        if (Python == null)
            return;
        var (code, output) = Run("seed.py", "--out-dir", Folder);
        Assert.True(code == 0, output);
        Output = output;
    }

    public IDbConnectionFactory Production => new SqliteConnectionFactory(ProductionFile);
    public IDbConnectionFactory Application => new SqliteConnectionFactory(ApplicationFile);

    public ProductionRepository Repository(AppSettings settings) => new(Production, Application, settings);

    // The settings a station has after its first exchange with the base.
    public async Task<AppSettings> SettingsAsync()
    {
        var settings = new AppSettings();
        var row = await new SharedSettingsRepository(Application, Production).GetAsync();
        SharedSettings.Deserialize(row!.Json)!.ApplyTo(settings);
        return settings;
    }

    public static (int Code, string Output) Run(string script, params string[] arguments)
    {
        var start = new ProcessStartInfo(Python!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-B"); // no __pycache__ in the repository
        start.ArgumentList.Add(Path.Combine(Root(), "database", script));
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.StandardOutputEncoding = start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpigaDashboards.sln")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static bool Works(string name)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(name, "-c \"import sqlite3\"")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (!Directory.Exists(Folder))
            return;
        SqliteFiles.Release(ProductionFile);
        SqliteFiles.Release(ApplicationFile);
        Directory.Delete(Folder, recursive: true);
    }
}

// The demo data must behave as the plant's in the application: read here
// through its own repositories, not with the seed's own arithmetic.
// Clears the static day cache, as DayStoreTests: same collection, not in parallel.
[Collection("ProductionDayCache")]
public class SeedDataTests(SeedData seed) : IClassFixture<SeedData>
{
    [PythonFact]
    public async Task The_application_starts_on_it_and_has_nothing_to_migrate()
    {
        var db = new AppDb(AppDbOptions.ForSqliteFile(seed.ApplicationFile));
        var migrator = new Migrator(db);
        Assert.Equal(0, await migrator.MigrateAsync());
        Assert.Null(migrator.Warning);
        using var c = await db.OpenAsync();
        Assert.Equal(Migrator.ScriptVersions(AppDbProvider.Sqlite), await c.QueryAsync<int>("SELECT Version FROM SchemaVersion ORDER BY Version"));
        Assert.Empty(await c.QueryAsync("PRAGMA foreign_key_check"));

        // Same tables, columns and indexes as a database made by the application.
        using var app = new TestApp();
        using var fresh = await app.Db.OpenAsync();
        const string schema = "SELECT type || ' ' || name || ' ' || COALESCE(sql, '') FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY 1";
        static string OneLine(string sql) => string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal((await fresh.QueryAsync<string>(schema)).Select(OneLine), (await c.QueryAsync<string>(schema)).Select(OneLine));
        const string reasons = "SELECT Kind || Label || SortOrder FROM WasteReasons WHERE IsActive = 1 ORDER BY SortOrder";
        Assert.Equal(await fresh.QueryAsync<string>(reasons), await c.QueryAsync<string>(reasons));
    }

    // N4: a stop without a cause in a planned slot, on Arrêts and in its sheet.
    [PythonFact]
    public async Task Arrets_explains_the_stops_of_a_planned_slot_as_the_other_screens()
    {
        using var app = new TestApp();
        app.Clock.Now = DateTime.Now;
        var admin = await app.SetupAdminAsync();
        var settings = new AppSettings();
        var service = new Spiga.UI.Services.StopListService(seed.Production, app.Options, settings, new TeamScheduleService(settings), app.Clock);
        var filter = new Spiga.UI.Services.StopsFilter(service.Today.AddDays(-2), service.Today);
        var stop = (await service.SearchAsync(admin, filter)).Stops.First(s => !s.IsLive && !s.IsMostlyNoData && !s.IsContinuation);
        Assert.Equal(("Arrêt", "—", true), (stop.TypeLabel, stop.CauseLabel, stop.NeedsCause));

        await new PlanningRepository(app.AppData, seed.Production).SaveEventAsync(new MaintenanceEvent
        {
            MachineId = stop.MachineId, Kind = SlotKind.PlannedStop, Task = "Nettoyage planifié",
            PlannedStart = stop.Start.AddMinutes(-1), DurationMinutes = (int)stop.TotalMinutes + 3,
        });
        var explained = (await service.SearchAsync(admin, filter)).Stops.First(s => s.MachineId == stop.MachineId && s.Start == stop.Start);
        Assert.Equal(("Arrêt planifié", "Nettoyage planifié", false), (explained.TypeLabel, explained.CauseLabel, explained.NeedsCause));
    }

    // No « version 2.0 » banner, and Paramètres can be saved.
    [PythonFact]
    public async Task The_shared_settings_are_in_the_application_database_and_can_be_saved()
    {
        Assert.Equal(PlantDataMode.Application, await new PlantDataLocation(seed.Application, seed.Production).ModeAsync());
        // Without the application database too: the production one has no 2.0 table.
        using var app = new TestApp();
        Assert.Equal(PlantDataMode.Application, await new PlantDataLocation(app.AppData, seed.Production).ModeAsync());

        var copy = Path.Combine(seed.Folder, "settings.db");
        File.Copy(seed.ApplicationFile, copy, overwrite: true);
        var shared = new SharedSettingsRepository(new SqliteConnectionFactory(copy), seed.Production);
        var row = (await shared.GetAsync())!;
        Assert.NotNull(await shared.SaveAsync(row.Json, row.Version, "TEST-PC"));
        SqliteFiles.Release(copy);
    }

    // The demo plant is the application's own, to the gram.
    [PythonFact]
    public async Task The_settings_of_the_demo_are_the_defaults_of_the_application()
    {
        var defaults = new AppSettings();
        var settings = await seed.SettingsAsync();
        static string Rates(AppSettings s) => string.Join("\n", s.NominalRates.OrderBy(r => r.MachineId).ThenBy(r => r.WeightGrams)
            .Select(r => $"{r.MachineId} {r.WeightGrams} {r.RatePerMinute} {r.TareGrams}"));
        Assert.Equal(Rates(defaults), Rates(settings));
        Assert.Equal(defaults.MachineTrsTargets.OrderBy(t => t.Key), settings.MachineTrsTargets.OrderBy(t => t.Key));
        Assert.Equal(defaults.StopThresholdMinutes, settings.StopThresholdMinutes);
        static string Json(object o) => JsonSerializer.Serialize(o);
        Assert.Equal(Json(defaults.PlannedBreaks), Json(settings.PlannedBreaks));
        Assert.Equal(Json(defaults.TeamRotation), Json(settings.TeamRotation));
        Assert.Equal(Json(defaults.DashboardLines), Json(settings.DashboardLines));
    }

    [PythonFact]
    public async Task Each_line_and_weight_produced_has_a_rate_or_a_chosen_target()
    {
        var settings = new AppSettings();
        using var c = seed.Production.CreateConnection();
        var produced = (await c.QueryAsync<(string Line, double Target)>(
            "SELECT DISTINCT numero_linea, CAST(peso_netto_impostato AS REAL) FROM produzione")).ToList();
        Assert.Equal(new AppSettings().MachineTrsTargets.Keys.Order(), produced.Select(p => p.Line).Distinct().Order());
        using var a = seed.Application.CreateConnection();
        var staged = (await a.QueryAsync<(string Line, double Target)>("SELECT DISTINCT MachineId, ReceivedTarget FROM TargetChoices WHERE ByWeight = 0")).ToHashSet();
        Assert.All(produced, p => Assert.True(settings.FindNominalRate(p.Line, p.Target) > 0 || staged.Contains(p), $"{p.Line} {p.Target} g"));
        // The odd targets are an exception, and one is left to check.
        Assert.Equal(3, staged.Count);
        ProductionRepository.ClearDayCache();
        var runs = await seed.Repository(await seed.SettingsAsync()).GetTargetRunsAsync(fresh: true);
        Assert.Contains(runs, r => r.MachineId == "PC02" && TargetRun.Same(r.Received, 450));
        Assert.DoesNotContain(runs, r => r.MachineId is "RIC1" or "PC01");
        // Found by the application itself: 1000 g asked, packs of 800 g.
        Assert.Contains(runs, r => r is { MachineId: "CC04", ByWeight: true, MeasuredWeight: > 780 and < 830 });
    }

    [PythonFact]
    public async Task Nine_causes_out_of_ten_match_a_stop_the_application_detects()
    {
        var settings = await seed.SettingsAsync();
        var repository = seed.Repository(settings);
        var from = settings.DataStartDate;
        var to = DateTime.Now;
        var lines = settings.MachineTrsTargets.Keys.ToList();
        var stops = StopDetector.Detect(await repository.GetLineSegmentsAsync(lines, from, to), from, to, settings,
            new TeamScheduleService(settings), new Dictionary<string, string>());
        var detected = stops.Count;
        using var c = seed.Application.CreateConnection();
        var causes = (await c.QueryAsync<StopQualification>("SELECT * FROM PlanStopQualifications")).ToList();
        Assert.True(causes.Count > 500, $"{causes.Count} causes");

        // A cause that matches no detected stop is listed as one more stop.
        var all = StopMatching.WithQualifications(stops, causes, new Dictionary<string, string>(), from, to);
        var unmatched = all.Count - detected;
        Assert.True(unmatched <= causes.Count * 0.1, $"{unmatched} causes of {causes.Count} match no stop");
        var qualified = all.Count(s => s.Qualification != null) - unmatched;
        Assert.True(qualified >= detected * 0.9, $"{qualified} stops of {detected} have a cause");
        // Some are left to qualify, on the last day too.
        Assert.Contains(all, s => s.Qualification == null && s.Start > to.AddHours(-24));
        // Same team as the application gives the stop.
        Assert.All(stops.Where(s => s.Qualification?.StopStart == s.Start), s => Assert.Equal(s.Team, s.Qualification!.Team));
    }

    [PythonFact]
    public async Task The_trs_is_at_most_100_and_shows_the_three_colours()
    {
        ProductionRepository.ClearDayCache();
        var settings = await seed.SettingsAsync();
        var repository = seed.Repository(settings);
        var today = DateTime.Today;
        var averages = new Dictionary<string, double>();
        foreach (var line in settings.MachineTrsTargets.Keys)
        {
            var lots = await repository.GetLotsForMachinesAsync(new[] { line }, today.AddDays(-14), today, BucketSize.Day);
            foreach (var day in lots.GroupBy(l => l.StartTime.Date))
            {
                var trs = Trs(day.ToList());
                Assert.True(trs is null or (> 0 and <= 100), $"{line} {day.Key:d} : TRS {trs}");
            }
            averages[line] = Trs(lots) ?? 0;
        }
        var target = settings.MachineTrsTargets["CC01"];
        Assert.Contains(averages.Values, v => v >= target);
        Assert.Contains(averages.Values, v => v < target && v >= target * 0.75);
        Assert.Contains(averages.Values, v => v < target * 0.75);

        static double? Trs(IReadOnlyCollection<ProductionBucket> lots)
            => KpiCalculator.Summarize(lots, KpiCalculator.AvailabilityPercent(lots)).TrsPercent;
    }

    [PythonFact]
    public async Task The_packs_weigh_what_was_asked_and_some_are_rejected()
    {
        using var c = seed.Production.CreateConnection();
        // Out of the targets wrong on purpose (« Cibles à vérifier »).
        using var a = seed.Application.CreateConnection();
        var staged = (await a.QueryAsync<(string Line, double Target)>("SELECT DISTINCT MachineId, ReceivedTarget FROM TargetChoices WHERE ByWeight = 0")).ToHashSet();
        var runs = (await c.QueryAsync<(string Id, string Line, double Target, double Average, long Rejected)>(@"
SELECT ID_produzione, numero_linea, CAST(peso_netto_impostato AS REAL), CAST(media_totale AS REAL),
       MAX(confezioni_sotto_toll + confezioni_sopra_toll)
FROM produzione WHERE media_totale > 0 AND totale_confezioni > 5000 GROUP BY ID_produzione, peso_netto_impostato")).ToList();
        var normal = runs.Where(r => !staged.Contains((r.Line, r.Target))).ToList();
        var off = normal.Where(r => Math.Abs(r.Average - r.Target) > r.Target * 0.1).ToList();
        // CC04 runs once on 1000 g with packs of 800 g, for the application to find.
        Assert.All(off, r => Assert.Equal(("CC04", 1000.0), (r.Line, r.Target)));
        Assert.Single(off);
        Assert.All(normal, r => Assert.True(r.Rejected > 0, $"{r.Id}: no bag out of tolerance"));
        // One-minute snapshots keep their share of rejected bags.
        var today = await c.QuerySingleAsync<(long Bags, long Rejected)>(@"
SELECT SUM(b), SUM(r) FROM (
    SELECT MAX(totale_confezioni) - MIN(totale_confezioni) AS b,
           MAX(confezioni_sotto_toll + confezioni_sopra_toll) - MIN(confezioni_sotto_toll + confezioni_sopra_toll) AS r
    FROM produzione WHERE tempo_fine >= @from GROUP BY ID_produzione)", new { from = DateTime.Now.AddHours(-12).ToString("yyyy-MM-dd HH:mm:ss") });
        Assert.InRange((double)today.Rejected / today.Bags, 0.004, 0.015);
    }

    [PythonFact]
    public async Task The_roles_are_the_templates_and_every_account_opens_with_the_documented_password()
    {
        var db = new AppDb(AppDbOptions.ForSqliteFile(seed.ApplicationFile));
        var roles = await new RoleStore(db).ListAsync();
        Assert.Equal(RoleTemplates.All.Select(t => t.Code).Append(RoleTemplates.AdminCode).Order(), roles.Select(r => r.Code).Order());
        foreach (var template in RoleTemplates.All)
        {
            var role = roles.Single(r => r.Code == template.Code);
            Assert.Equal((template.Name, template.Description), (role.Name, role.Description));
            Assert.Equal(new PermissionSet(template.Permissions).Keys.Order(), role.Permissions.Keys.Order());
            Assert.Equal(template.Assignable.Order(), roles.Where(r => role.AssignableRoleIds.Contains(r.Id)).Select(r => r.Code).Order());
        }
        using var c = seed.Application.CreateConnection();
        var hashes = (await c.QueryAsync<string>("SELECT PasswordHash FROM Users")).ToList();
        Assert.True(hashes.Count >= 20);
        Assert.Equal(hashes.Count, hashes.Distinct().Count());
        Assert.Contains("Admin2026secure", seed.Output);
        Assert.All(hashes, h => Assert.True(PasswordHasher.Verify("Admin2026secure", h)));
    }

    [PythonFact]
    public async Task Every_module_has_rows_in_every_state()
    {
        using var c = seed.Application.CreateConnection();
        async Task HasAsync(string what, string sql) => Assert.True(await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM " + sql) > 0, what);
        foreach (var status in new[] { "Brouillon", "Renvoyee", "Validee", "Annulee" })
            await HasAsync("waste " + status, $"WasteEntries WHERE Status = '{status}'");
        foreach (var status in new[] { 0, 1, 2 })
        {
            await HasAsync($"order {status}", $"PlanProductionOrders WHERE Status = {status}");
            await HasAsync($"slot {status}", $"PlanMaintenanceEvents WHERE Status = {status}");
        }
        foreach (var absence in new[] { "A", "M", "AT", "C" })
            await HasAsync("absence " + absence, $"AttendanceLines WHERE Absence = '{absence}'");
        foreach (var (what, sql) in new[]
                 {
                     ("draft sheet", "AttendanceSheets WHERE Status = 'Brouillon'"),
                     ("corrected sheet", "AttendanceSheets WHERE Version > 2"),
                     ("replacement", "AttendanceLines WHERE ReplacesEmployeeId IS NOT NULL"),
                     ("renfort", "AttendanceLines WHERE IsRenfort = 1"),
                     ("permutation", "AttendancePermutations WHERE CancelledAt IS NULL"),
                     ("overtime decision", "OvertimeDecisions WHERE LiftedAt IS NULL"),
                     ("person who left", "StaffEmployees WHERE IsActive = 0"),
                     ("note", "Notes WHERE IsActive = 1"),
                     ("audit with both values", "AuditLog WHERE OldValue IS NOT NULL AND NewValue IS NOT NULL"),
                     ("inactive platform", "Platforms WHERE IsActive = 0"),
                 })
            await HasAsync(what, sql);
        // Nothing is dated after now but what is planned.
        foreach (var column in new[] { "WasteEntries.CreatedAt", "AttendanceSheets.CreatedAt", "AuditLog.At", "PlanStopQualifications.CreatedAt" })
        {
            var (table, name) = (column.Split('.')[0], column.Split('.')[1]);
            Assert.True(string.CompareOrdinal(await c.ExecuteScalarAsync<string>($"SELECT MAX({name}) FROM {table}"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")) <= 0, column);
        }
        // No address of the plant, no name of a computer.
        using var p = seed.Production.CreateConnection();
        Assert.All(await p.QueryAsync<string>("SELECT IPAddress FROM Machines"), ip => Assert.StartsWith("192.0.2.", ip));
    }

    [PythonFact]
    public void It_never_replaces_an_application_database_without_being_told()
    {
        var before = File.GetLastWriteTimeUtc(seed.ApplicationFile);
        var (code, output) = SeedData.Run("seed.py", "--out-dir", seed.Folder);
        Assert.NotEqual(0, code);
        Assert.Contains("--reset", output);
        Assert.Equal(before, File.GetLastWriteTimeUtc(seed.ApplicationFile));
        // SQLite files only.
        (code, _) = SeedData.Run("seed.py", "--reset", "--out-dir", "Server=.;Database=stats");
        Assert.NotEqual(0, code);
    }

    // live_seed.py carries the last production on: same averages, counters
    // that never go back, nobody else writing.
    [PythonFact]
    public void The_live_data_carries_the_history_on()
    {
        var copy = Path.Combine(seed.Folder, "live.db");
        File.Copy(seed.ProductionFile, copy, overwrite: true);
        using (var c = new SqliteConnection($"Data Source={copy};Pooling=False"))
        {
            c.Open();
            // The script was off for 90 minutes.
            var cut = DateTime.Now.AddMinutes(-90).ToString("yyyy-MM-dd HH:mm:ss");
            c.Execute("DELETE FROM produzione WHERE tempo_fine > @cut; DELETE FROM lotto WHERE ora_fine > @cut; UPDATE DemoLiveState SET StoppedUntil = NULL", new { cut });
            var (code, output) = SeedData.Run("live_seed.py", "--db", copy, "--app-db", Path.Combine(seed.Folder, "none.db"), "--once", "--seed", "1");
            Assert.True(code == 0, output);
            Assert.True(c.ExecuteScalar<long>("SELECT COUNT(*) FROM produzione WHERE tempo_fine > @cut", new { cut }) > 12 * 85);
            Assert.Equal(0, c.ExecuteScalar<long>(@"
SELECT COUNT(*) FROM (
    SELECT totale_confezioni - LAG(totale_confezioni) OVER w AS bags, media_totale - LAG(media_totale) OVER w AS drift
    FROM produzione WHERE tempo_fine > @from WINDOW w AS (PARTITION BY ID_produzione ORDER BY tempo_fine, progressivo))
WHERE bags < 0 OR ABS(drift) > 5", new { from = DateTime.Now.AddMinutes(-100).ToString("yyyy-MM-dd HH:mm:ss") }));
        }
    }

    // An old production file caught up beside a newer application database:
    // the causes already there are not covered by others.
    [PythonFact]
    public void The_live_data_never_adds_a_second_cause_at_the_same_time()
    {
        var production = Path.Combine(seed.Folder, "old.db");
        var application = Path.Combine(seed.Folder, "old-app.db");
        File.Copy(seed.ProductionFile, production, overwrite: true);
        File.Copy(seed.ApplicationFile, application, overwrite: true);
        using (var c = new SqliteConnection($"Data Source={production};Pooling=False"))
            c.Execute("DELETE FROM produzione WHERE tempo_fine > @cut; UPDATE DemoLiveState SET StoppedUntil = NULL",
                new { cut = DateTime.Now.AddHours(-30).ToString("yyyy-MM-dd HH:mm:ss") });
        var (code, output) = SeedData.Run("live_seed.py", "--db", production, "--app-db", application, "--once", "--seed", "1");
        Assert.True(code == 0, output);
        using var a = new SqliteConnection($"Data Source={application};Pooling=False");
        Assert.Equal(0, a.ExecuteScalar<long>(@"
SELECT COUNT(*) FROM PlanStopQualifications x JOIN PlanStopQualifications y ON x.MachineId = y.MachineId AND x.Id < y.Id
WHERE x.StopStart < y.StopEnd AND y.StopStart < x.StopEnd"));
    }

    // What tools/run-dev.ps1 runs at each start: the accounts and entries of
    // the PC stay, however old the production data are.
    [PythonFact]
    public void A_dev_start_keeps_the_existing_application_database()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"spiga-seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var application = Path.Combine(folder, "spiga_suivi.db");
            File.Copy(seed.ApplicationFile, application);
            var before = File.ReadAllBytes(application);

            var (code, output) = SeedData.Run("seed.py", "--if-missing", "--out-dir", folder);

            Assert.True(code == 0, output);
            Assert.Equal(before, File.ReadAllBytes(application));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
