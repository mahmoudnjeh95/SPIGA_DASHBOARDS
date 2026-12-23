// DEMO-TEMP: temporary, for the presentation to management; to remove afterwards
// (delete this file and every line marked DEMO-TEMP).
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Staff;
using Spiga.Core.Waste;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// What the demonstration file holds, shown in the banner.
public sealed record DemoInfo(DateTime GeneratedAt, string GeneratedBy, DateTime FromDate, DateTime ToDate, string MachineSource,
    int Employees, int Sheets, int Replacements, int Permutations);

// Demonstration data of « Polyvalence et performance », to show management
// what the page tells over months before the plant has that history.
//
// Kept apart from the real data: a SQLite file of its own (the application's
// tables, created by the Migrator) beside the settings. It holds a copy of
// the real employees, their postings and the lignes; six months of pointage
// made up up to the last poste ended at the moment of the import (absences,
// lateness, replacements, renforts, permutations, packaging waste); and a
// copy of the real hour buckets and stop causes of the machines (repeated
// back by whole weeks when the real history is shorter), changed by what
// the pointage says (a machine left without its conducteur stops, a weak
// replacement runs it slower). The real databases are only read.
//
// Only the owners (helmi.b) see the button and, once imported, the demo on
// that page; every other user keeps the real data. « Revenir aux données
// réelles » deletes the file.
public sealed class PolyvalenceDemo(
    IStaffStore realStaff, ProductionRepository repository, PlantData plant, AppSettings settings, IAuditLog audit, TimeProvider clock,
    string? folder = null)
{
    public static readonly IReadOnlySet<string> Owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "helmi.b" };

    public const int Months = 6;

    private readonly string _folder = folder ?? Path.Combine(SettingsService.SettingsFolder, "demo");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DemoInfo? _info;

    public string FilePath => Path.Combine(_folder, "polyvalence-demo.db");

    public static bool IsOwner(Actor? actor) => actor != null && Owners.Contains(actor.User.Login.Trim());

    public bool IsLoaded => File.Exists(FilePath);

    // The import running, and where it is (for every window of the owner).
    public bool IsBusy { get; private set; }
    public string? Progress { get; private set; }
    public event Action? Changed;

    private AppDbOptions Options => AppDbOptions.ForSqliteFile(FilePath);

    public IAttendanceStore Attendance => new AttendanceStore(new AppDb(Options));
    public IStaffStore Staff => new StaffStore(new AppDb(Options));
    public IWasteStore Waste => new WasteStore(new AppDb(Options));

    public async Task<DemoInfo?> InfoAsync()
    {
        if (!IsLoaded)
            return _info = null;
        if (_info != null)
            return _info;
        await using var c = new SqliteConnection(Options.ConnectionString);
        await c.OpenAsync();
        var values = (await c.QueryAsync<(string Key, string Value)>("SELECT Key, Value FROM DemoInfo"))
            .ToDictionary(r => r.Key, r => r.Value);
        string V(string k) => values.GetValueOrDefault(k, "");
        DateTime D(string k) => DateTime.TryParse(V(k), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : default;
        int N(string k) => int.TryParse(V(k), CultureInfo.InvariantCulture, out var n) ? n : 0;
        return _info = new DemoInfo(D("GeneratedAt"), V("GeneratedBy"), D("FromDate"), D("ToDate"), V("MachineSource"),
            N("Employees"), N("Sheets"), N("Replacements"), N("Permutations"));
    }

    // ---------- import ----------

    public async Task<DemoInfo> ImportAsync(Actor actor, string workstation)
    {
        if (!IsOwner(actor))
            throw new UnauthorizedAccessException("Seul le compte de démonstration peut importer les données de démonstration.");
        if (!await _gate.WaitAsync(0))
            throw new InvalidOperationException("Une importation des données de démonstration est déjà en cours.");
        var temp = Path.Combine(_folder, $"polyvalence-demo-{Guid.NewGuid():N}.tmp");
        try
        {
            IsBusy = true;
            Report("Lecture des employés et des lignes…");
            Directory.CreateDirectory(_folder);
            var now = clock.GetLocalNow().DateTime;
            var info = await BuildAsync(temp, actor.User.Login, now);
            SqliteConnection.ClearAllPools();
            Delete(FilePath);
            File.Move(temp, FilePath);
            _info = info;
            await audit.WriteAsync(new AuditEntry
            {
                At = now, UserLogin = actor.User.Login, Module = Modules.RhNominatif, Action = "demo.importer", Target = "Polyvalence et performance",
                Details = $"Données de démonstration importées : pointage du {info.FromDate:dd/MM/yyyy} au {info.ToDate:dd/MM/yyyy}, " +
                          $"{info.Employees} employés, {info.Sheets} feuilles. Machines : {info.MachineSource}.",
                Workstation = workstation,
            });
            return info;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Delete(temp);
            IsBusy = false;
            Progress = null;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    public async Task RemoveAsync(Actor actor, string workstation)
    {
        if (!IsOwner(actor))
            throw new UnauthorizedAccessException("Seul le compte de démonstration peut supprimer les données de démonstration.");
        await _gate.WaitAsync();
        try
        {
            SqliteConnection.ClearAllPools();
            Delete(FilePath);
            _info = null;
            await audit.WriteAsync(new AuditEntry
            {
                At = clock.GetLocalNow().DateTime, UserLogin = actor.User.Login, Module = Modules.RhNominatif, Action = "demo.supprimer",
                Target = "Polyvalence et performance", Details = "Données de démonstration supprimées : retour aux données réelles.", Workstation = workstation,
            });
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    private void Report(string text)
    {
        Progress = text;
        Changed?.Invoke();
    }

    private static void Delete(string path)
    {
        foreach (var f in new[] { path, path + "-wal", path + "-shm" })
            if (File.Exists(f))
                File.Delete(f);
    }

    private async Task<DemoInfo> BuildAsync(string path, string login, DateTime now)
    {
        var options = AppDbOptions.ForSqliteFile(path);
        var db = new AppDb(options);
        await new Migrator(db).MigrateAsync();

        var employees = (await realStaff.ListEmployeesAsync()).Where(e => e.Postings.Count > 0).ToList();
        // Sheets of nobody: an empty demonstration that says it succeeded.
        if (employees.Count == 0)
            throw new RuleViolationException("Aucun employé avec une affectation : saisissez d'abord le personnel (Personnel et lignes), puis importez.");
        var lines = await realStaff.ListLinesAsync();
        var machines = await plant.GetMachinesAsync();
        var toDate = Shifts.ProductionDate(now);
        var fromDate = toDate.AddMonths(-Months).AddDays(1);

        using (var c = await db.OpenAsync())
        using (var t = c.BeginTransaction())
        {
            foreach (var l in lines)
                await c.ExecuteAsync("INSERT INTO StaffLines (Id, Name, Machines, IsActive) VALUES (@Id, @Name, @Machines, @IsActive)",
                    new { l.Id, l.Name, Machines = DataScope.ToCsv(l.Machines), l.IsActive }, t);
            foreach (var e in employees)
            {
                await c.ExecuteAsync("INSERT INTO StaffEmployees (Id, Matricule, FullName, IsActive, InactiveFrom) VALUES (@Id, @Matricule, @FullName, @IsActive, @InactiveFrom)",
                    new { e.Id, e.Matricule, e.FullName, e.IsActive, e.InactiveFrom }, t);
                // The first posting goes back to the start of the demo.
                var first = e.Postings.OrderBy(p => p.ValidFrom).ThenBy(p => p.Id).First();
                foreach (var p in e.Postings)
                    await c.ExecuteAsync(
                        @"INSERT INTO StaffPostings (EmployeeId, ValidFrom, Team, [Function], MachineId, LineId, CreatedBy, CreatedAt)
                          VALUES (@EmployeeId, @ValidFrom, @Team, @Function, @MachineId, @LineId, @CreatedBy, @CreatedAt)",
                        new
                        {
                            p.EmployeeId, ValidFrom = p == first && p.ValidFrom.Date > fromDate ? fromDate : p.ValidFrom.Date, p.Team,
                            Function = p.Function.ToString(), p.MachineId, p.LineId, p.CreatedBy, p.CreatedAt,
                        }, t);
            }
            t.Commit();
        }

        Report($"Création du pointage de {Months} mois ({employees.Count} employés)…");
        var store = new AttendanceStore(db);
        var reasons = (await new WasteStore(db).ListReasonsAsync(WasteKind.Emballage)).Where(r => r.IsActive).Select(r => r.Label).ToList();
        var pointage = await Task.Run(() =>
            new PolyvalenceDemoGenerator(employees, lines, plant, machines, reasons).Generate(fromDate, toDate, now));
        var done = 0;
        foreach (var s in pointage.Sheets)
        {
            await store.InsertAsync(s, new AttendanceRevision
            {
                Version = 1, At = s.ValidatedAt ?? s.CreatedAt, UserLogin = PolyvalenceDemoGenerator.Author, Action = "validee",
                Changes = "Données de démonstration", Note = "",
            });
            if (++done % 50 == 0)
                Report($"Pointage : {done} / {pointage.Sheets.Count} feuilles…");
        }
        var permutations = new PermutationStore(db);
        foreach (var p in pointage.Permutations)
            await permutations.InsertAsync(p);
        Report("Déchets d'emballage…");
        using (var c = await db.OpenAsync())
        using (var t = c.BeginTransaction())
        {
            foreach (var w in pointage.Waste)
                await c.ExecuteAsync(
                    @"INSERT INTO WasteEntries (Kind, ProductionDate, ShiftId, Team, Sector, MachineId, Quantity, Unit, Reason, Comment, Status,
                                                CreatedBy, CreatedAt, ValidatedBy, ValidatedAt, Version)
                      VALUES (@Kind, @ProductionDate, @ShiftId, @Team, @Sector, @MachineId, @Quantity, @Unit, @Reason, @Comment, @Status,
                              @CreatedBy, @CreatedAt, @ValidatedBy, @ValidatedAt, 1)",
                    new
                    {
                        Kind = w.Kind.ToString(), ProductionDate = w.ProductionDate.Date, w.ShiftId, w.Team, w.Sector, w.MachineId, w.Quantity, w.Unit,
                        w.Reason, w.Comment, Status = w.Status.ToString(), w.CreatedBy, w.CreatedAt, w.ValidatedBy, w.ValidatedAt,
                    }, t);
            t.Commit();
        }

        // The machines: a copy of the real history, changed by the pointage.
        var from = Shifts.Start(fromDate, 1);
        var (lots, qualifications, source) = await CopyMachinesAsync(machines, from, now);
        Report("Arrêts et performance des machines…");
        qualifications.AddRange(await Task.Run(() => DemoMachines.Apply(lots, pointage.Effects, plant)));
        await SaveMachinesAsync(db, lots, qualifications);

        var info = new DemoInfo(now, login, fromDate, toDate, source, employees.Count, pointage.Sheets.Count,
            pointage.Sheets.Sum(s => s.Lines.Count(l => l.IsActing)), pointage.Permutations.Count);
        using (var c = await db.OpenAsync())
        {
            foreach (var (k, v) in new (string, string)[]
                     {
                         ("GeneratedAt", info.GeneratedAt.ToString("s", CultureInfo.InvariantCulture)), ("GeneratedBy", login),
                         ("FromDate", fromDate.ToString("s", CultureInfo.InvariantCulture)), ("ToDate", toDate.ToString("s", CultureInfo.InvariantCulture)),
                         ("MachineSource", source), ("Employees", employees.Count.ToString(CultureInfo.InvariantCulture)),
                         ("Sheets", info.Sheets.ToString(CultureInfo.InvariantCulture)), ("Replacements", info.Replacements.ToString(CultureInfo.InvariantCulture)),
                         ("Permutations", info.Permutations.ToString(CultureInfo.InvariantCulture)),
                     })
                await c.ExecuteAsync("INSERT INTO DemoInfo (Key, Value) VALUES (@k, @v)", new { k, v });
        }
        return info;
    }

    // The real hour buckets and stop causes since the start of the demo (or
    // of the plant's data), a week at a time; repeated back when shorter
    // than the demo. Made up only when the production database has nothing.
    private async Task<(List<ProductionBucket>, List<StopQualification>, string)> CopyMachinesAsync(
        IReadOnlyList<PlantMachine> machines, DateTime from, DateTime now)
    {
        var realFrom = settings.DataStartDate > from ? settings.DataStartDate : from;
        var ids = machines.Select(m => m.Id).ToList();
        var real = new List<ProductionBucket>();
        var qualifications = new List<StopQualification>();
        try
        {
            for (var start = realFrom; start < now; start = start.AddDays(7))
            {
                var end = start.AddDays(7) < now ? start.AddDays(7) : now;
                Report($"Copie des données réelles des machines : semaine du {start:dd/MM/yyyy}…");
                real.AddRange(await repository.GetLotsForMachinesAsync(ids, start, end));
            }
            qualifications = await repository.GetStopQualificationsAsync(realFrom, now);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Démonstration : données réelles des machines illisibles : " + ex.Message);
            real.Clear();
            qualifications.Clear();
        }
        // The first hour with production is where the real history starts.
        var firstReal = real.Where(b => b.TotalBags > 0).Select(b => b.StartTime).DefaultIfEmpty(now).Min();
        if ((now - firstReal).TotalDays < 7)
            return (DemoMachines.Synthetic(machines, plant, from, now), new List<StopQualification>(),
                "données de machines générées (pas assez d'historique réel)");
        var startDay = Shifts.Start(Shifts.ProductionDate(firstReal), 1);
        real = real.Where(b => b.StartTime >= startDay).ToList();
        qualifications = qualifications.Where(q => q.StopStart >= startDay).ToList();
        var source = startDay <= from
            ? $"copie des données réelles du {from:dd/MM/yyyy} au {now:dd/MM/yyyy}"
            : $"copie des données réelles du {startDay:dd/MM/yyyy} au {now:dd/MM/yyyy}, répétée par semaines entières avant le {startDay:dd/MM/yyyy}";
        return (DemoMachines.Tile(real, from, startDay, now), DemoMachines.Tile(qualifications, from, startDay, now), source);
    }

    private sealed class BucketRow
    {
        public string MachineId { get; set; } = "";
        public string ProductionId { get; set; } = "";
        public string ProductCode { get; set; } = "";
        public string? ProductName { get; set; }
        public double TargetNetWeight { get; set; }
        public int ShiftId { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime EndTime { get; set; }
        public long TotalBags { get; set; }
        public long BagsUnderTolerance { get; set; }
        public long BagsInTolerance { get; set; }
        public long BagsOverTolerance { get; set; }
        public long BagsIndeterminate { get; set; }
        public long MetalRejects { get; set; }
        public double ObservedMinutes { get; set; }
        public double RunMinutes { get; set; }
        public double PlannedStopMinutes { get; set; }
        public double MaxSpeedBagsPerMinute { get; set; }
        public long SteadyBags { get; set; }
        public double SteadyMinutes { get; set; }
        public double IdealMinutes { get; set; }
        public double RatedRunMinutes { get; set; }
        public double NominalRate { get; set; }
        public string WeightParts { get; set; } = "";
    }

    private const string MachineTables = @"
CREATE TABLE IF NOT EXISTS DemoInfo (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS DemoBuckets (
    MachineId TEXT NOT NULL, ProductionId TEXT NOT NULL, ProductCode TEXT NOT NULL, ProductName TEXT NULL, TargetNetWeight REAL NOT NULL,
    ShiftId INTEGER NOT NULL, StartTime TEXT NOT NULL, EndTime TEXT NOT NULL,
    TotalBags INTEGER NOT NULL, BagsUnderTolerance INTEGER NOT NULL, BagsInTolerance INTEGER NOT NULL, BagsOverTolerance INTEGER NOT NULL,
    BagsIndeterminate INTEGER NOT NULL, MetalRejects INTEGER NOT NULL, ObservedMinutes REAL NOT NULL, RunMinutes REAL NOT NULL,
    PlannedStopMinutes REAL NOT NULL, MaxSpeedBagsPerMinute REAL NOT NULL, SteadyBags INTEGER NOT NULL, SteadyMinutes REAL NOT NULL,
    IdealMinutes REAL NOT NULL, RatedRunMinutes REAL NOT NULL, NominalRate REAL NOT NULL, WeightParts TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS IX_DemoBuckets_Start ON DemoBuckets (StartTime);
CREATE TABLE IF NOT EXISTS DemoStopQualifications (
    MachineId TEXT NOT NULL, StopStart TEXT NOT NULL, StopEnd TEXT NOT NULL, ShiftDate TEXT NOT NULL, ShiftId INTEGER NOT NULL,
    Team TEXT NOT NULL, CauseCode TEXT NOT NULL, Comment TEXT NULL);
CREATE INDEX IF NOT EXISTS IX_DemoStopQualifications_Start ON DemoStopQualifications (StopStart);";

    private static async Task SaveMachinesAsync(AppDb db, List<ProductionBucket> lots, List<StopQualification> qualifications)
    {
        using var c = await db.OpenAsync();
        await c.ExecuteAsync(MachineTables);
        using var t = c.BeginTransaction();
        await c.ExecuteAsync(
            @"INSERT INTO DemoBuckets VALUES (@MachineId, @ProductionId, @ProductCode, @ProductName, @TargetNetWeight, @ShiftId, @StartTime, @EndTime,
                @TotalBags, @BagsUnderTolerance, @BagsInTolerance, @BagsOverTolerance, @BagsIndeterminate, @MetalRejects, @ObservedMinutes, @RunMinutes,
                @PlannedStopMinutes, @MaxSpeedBagsPerMinute, @SteadyBags, @SteadyMinutes, @IdealMinutes, @RatedRunMinutes, @NominalRate, @WeightParts)",
            lots.Select(b => new BucketRow
            {
                MachineId = b.MachineId, ProductionId = b.ProductionId, ProductCode = b.ProductCode, ProductName = b.ProductName,
                TargetNetWeight = b.TargetNetWeight, ShiftId = b.ShiftId, StartTime = b.StartTime, EndTime = b.EndTime, TotalBags = b.TotalBags,
                BagsUnderTolerance = b.BagsUnderTolerance, BagsInTolerance = b.BagsInTolerance, BagsOverTolerance = b.BagsOverTolerance,
                BagsIndeterminate = b.BagsIndeterminate, MetalRejects = b.MetalRejects, ObservedMinutes = b.ObservedMinutes, RunMinutes = b.RunMinutes,
                PlannedStopMinutes = b.PlannedStopMinutes, MaxSpeedBagsPerMinute = b.MaxSpeedBagsPerMinute, SteadyBags = b.SteadyBags,
                SteadyMinutes = b.SteadyMinutes, IdealMinutes = b.IdealMinutes, RatedRunMinutes = b.RatedRunMinutes, NominalRate = b.NominalRate,
                WeightParts = JsonSerializer.Serialize(b.WeightParts),
            }), t);
        await c.ExecuteAsync(
            @"INSERT INTO DemoStopQualifications VALUES (@MachineId, @StopStart, @StopEnd, @ShiftDate, @ShiftId, @Team, @CauseCode, @Comment)",
            qualifications.Select(q => new { q.MachineId, q.StopStart, q.StopEnd, q.ShiftDate, q.ShiftId, q.Team, q.CauseCode, q.Comment }), t);
        t.Commit();
    }

    // ---------- reading ----------

    // The hour buckets and stop causes of the demo over [from, to).
    public async Task<(List<ProductionBucket> Lots, List<StopQualification> Qualifications)> MachinesAsync(DateTime from, DateTime to)
    {
        await Spiga.Data.OffUiThread.Switch();
        await using var c = new SqliteConnection(Options.ConnectionString);
        await c.OpenAsync();
        var rows = await c.QueryAsync<BucketRow>("SELECT * FROM DemoBuckets WHERE StartTime >= @from AND StartTime < @to", new { from, to });
        var lots = rows.Select(r =>
        {
            var b = new ProductionBucket
            {
                MachineId = r.MachineId, ProductionId = r.ProductionId, ProductCode = r.ProductCode, ProductName = r.ProductName,
                TargetNetWeight = r.TargetNetWeight, ShiftId = r.ShiftId, StartTime = r.StartTime, EndTime = r.EndTime, TotalBags = r.TotalBags,
                BagsUnderTolerance = r.BagsUnderTolerance, BagsInTolerance = r.BagsInTolerance, BagsOverTolerance = r.BagsOverTolerance,
                BagsIndeterminate = r.BagsIndeterminate, MetalRejects = r.MetalRejects, ObservedMinutes = r.ObservedMinutes, RunMinutes = r.RunMinutes,
                PlannedStopMinutes = r.PlannedStopMinutes, MaxSpeedBagsPerMinute = r.MaxSpeedBagsPerMinute, SteadyBags = r.SteadyBags,
                SteadyMinutes = r.SteadyMinutes, IdealMinutes = r.IdealMinutes, RatedRunMinutes = r.RatedRunMinutes, NominalRate = r.NominalRate,
            };
            if (!string.IsNullOrEmpty(r.WeightParts))
                b.WeightParts.AddRange(JsonSerializer.Deserialize<List<WeightPart>>(r.WeightParts) ?? new());
            return b;
        }).ToList();
        var qualifications = (await c.QueryAsync<StopQualification>(
            "SELECT MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode, Comment FROM DemoStopQualifications WHERE StopEnd > @from AND StopStart < @to",
            new { from, to })).ToList();
        return (lots, qualifications);
    }
}
