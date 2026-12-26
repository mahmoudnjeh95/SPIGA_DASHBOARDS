using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Staff;
using Spiga.Core.Waste;
using Spiga.Data;

namespace Spiga.Tests;

// Closes the pooled connections to one test database file, under every
// connection string the tests and the stores open it with, so the file can
// be read whole or deleted. SqliteConnection.ClearAllPools() would also close
// the connections of the tests running in parallel in other classes, which
// then fail with "Cannot access a disposed object" (SQLitePCL.sqlite3).
public static class SqliteFiles
{
    public static void Release(string path)
    {
        var strings = new[]
        {
            $"Data Source={path}",
            AppDbOptions.ForSqliteFile(path).ConnectionString,
            new SpigaDashboards.App.Data.SqliteConnectionFactory(path).CreateConnection().ConnectionString,
        };
        foreach (var connectionString in strings.Distinct())
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }
    }
}

public sealed class FixedClock(DateTime now) : TimeProvider
{
    public DateTime Now { get; set; } = now;
    // Unspecified: a DateTime.Now given as Now is refused with a zero offset
    // on a PC that is not on UTC.
    public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Now, DateTimeKind.Unspecified), TimeSpan.Zero);
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

public sealed class FakePlant : IPlantReferential
{
    public Task<IReadOnlyList<PlantMachine>> GetMachinesAsync() => Task.FromResult<IReadOnlyList<PlantMachine>>(new[]
    {
        new PlantMachine("CC01", "Contrôle CC01", Sectors.Couscous),
        new PlantMachine("PC01", "Peseuse PC01", Sectors.PateCourte),
        new PlantMachine("PC02", "Peseuse PC02", Sectors.PateCourte),
        new PlantMachine("PL01", "Ligne PL01", Sectors.PateLongue),
    });

    public IReadOnlyList<string> Teams { get; } = new[] { "Equipe A", "Equipe B" };

    // Matin = Equipe B, other postes = Equipe A.
    public string TeamOnShift(DateTime productionDate, int shiftId) => shiftId == 1 ? "Equipe B" : "Equipe A";
}

// A fresh application database (temporary SQLite file) with every service
// wired as the hosts wire them.
public sealed class TestApp : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"spiga-test-{Guid.NewGuid():N}.db");

    public TestApp()
    {
        Db = new AppDb(AppDbOptions.ForSqliteFile(_path));
        new Migrator(Db).MigrateAsync().GetAwaiter().GetResult();
        Users = new UserStore(Db);
        Roles = new RoleStore(Db);
        Platforms = new PlatformStore(Db);
        Settings = new SettingsStore(Db);
        Audit = new AuditStore(Db);
        Waste = new WasteStore(Db);
        var client = new ClientInfo { Workstation = "TEST-PC" };
        Auth = new AuthService(Users, Roles, Settings, Audit, Clock, client);
        Admin = new AccessAdminService(Users, Roles, Platforms, Settings, Audit, Clock, client);
        WasteService = new WasteService(Waste, new FakePlant(), Settings, Audit, Clock, client);
        StaffStore = new StaffStore(Db);
        AttendanceStore = new AttendanceStore(Db);
        Staff = new StaffService(StaffStore, new FakePlant(), Audit, Clock, client);
        OvertimeStore = new OvertimeStore(Db);
        Overtime = new OvertimeService(OvertimeStore, AttendanceStore, StaffStore, Settings, new FakePlant(), Audit, Clock, client);
        PermutationStore = new PermutationStore(Db);
        Rules = new RulesService(Settings, Audit, Clock, client);
        Attendance = new AttendanceService(AttendanceStore, StaffStore, new FakePlant(), Audit, Clock, client, Overtime, PermutationStore, Rules);
    }

    public FixedClock Clock { get; } = new(new DateTime(2026, 11, 17, 10, 0, 0));

    // The same application database, as the dashboard's repositories see it.
    public SpigaDashboards.App.Data.ConnectionStringFactory AppData
        => new(SpigaDashboards.App.Models.DatabaseProvider.Sqlite, $"Data Source={_path}");
    public AppDbOptions Options => AppDbOptions.ForSqliteFile(_path);
    public AppDb Db { get; }
    public UserStore Users { get; }
    public RoleStore Roles { get; }
    public PlatformStore Platforms { get; }
    public SettingsStore Settings { get; }
    public AuditStore Audit { get; }
    public WasteStore Waste { get; }
    public AuthService Auth { get; }
    public AccessAdminService Admin { get; }
    public WasteService WasteService { get; }
    public StaffStore StaffStore { get; }
    public AttendanceStore AttendanceStore { get; }
    public StaffService Staff { get; }
    public AttendanceService Attendance { get; }
    public OvertimeStore OvertimeStore { get; }
    public OvertimeService Overtime { get; }
    public PermutationStore PermutationStore { get; }
    public RulesService Rules { get; }

    public const string AdminPassword = "Admin2026secure";

    public Task<Actor> SetupAdminAsync(bool templates = true)
        => Auth.CreateFirstAdminAsync("admin", "Administrateur L2I", AdminPassword, templates);

    // Without "Couvrir plusieurs équipes" an account is bound to one team:
    // Equipe B (the team of poste 1 in TestPlant) unless the scope names one.
    public static RoleAssignment As(Role role, DataScope? scope = null, DateTime? from = null, DateTime? to = null)
    {
        scope ??= DataScope.Everything;
        if (scope.Team == null && !role.EffectivePermissions.Has(Perm.EquipesMultiples))
            scope = scope with { Team = DefaultTeam };
        return new() { RoleId = role.Id, RoleName = role.Name, Scope = scope, ValidFrom = from, ValidTo = to };
    }

    public const string DefaultTeam = "Equipe B";

    public async Task<Role> RoleAsync(string code) => await Roles.GetByCodeAsync(code) ?? throw new InvalidOperationException(code);

    // Creates an account with one role (by code) and signs it in with a known password.
    public async Task<Actor> UserAsync(Actor admin, string login, string roleCode, DataScope? scope = null)
        => await UserAsync(admin, login, As(await RoleAsync(roleCode), scope));

    public async Task<Actor> UserAsync(Actor admin, string login, params RoleAssignment[] assignments)
    {
        var temporary = await Admin.CreateUserAsync(admin, new UserDraft(login, login, assignments));
        var first = await Auth.LoginAsync(login, temporary);
        await Auth.ChangePasswordAsync(first.Actor!, temporary, "Password2026x");
        return (await Auth.LoginAsync(login, "Password2026x")).Actor!;
    }

    public static DataScope Sector(string sector) => new(new[] { sector }, null, Array.Empty<string>());
    public static DataScope Team(string team) => new(Array.Empty<string>(), team, Array.Empty<string>());

    public async Task<IReadOnlyList<AuditEntry>> AuditAsync()
        => await Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue));

    public void Dispose()
    {
        SqliteFiles.Release(_path);
        try { File.Delete(_path); } catch (IOException) { }
    }
}
