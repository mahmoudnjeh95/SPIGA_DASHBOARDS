using Dapper;
using Microsoft.Data.Sqlite;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using Xunit;

namespace Spiga.Tests;

// SH-01 / ADM-03: a renamed team keeps its accounts, its people and its data.
public sealed class TeamRenameTests
{
    private static readonly ChangeAuthor Amel = new("amel", "Amel Ben Salah", "PC-1");

    private static SqliteConnection Open(IDbConnectionFactory f)
    {
        var c = (SqliteConnection)f.CreateConnection();
        c.Open();
        return c;
    }

    private static void Fill(TestApp app)
    {
        using var c = Open(app.AppData);
        c.Execute("PRAGMA foreign_keys = OFF");
        foreach (var team in new[] { "Equipe A", "Equipe B" })
            c.Execute(@"
                INSERT INTO UserRoles (UserId, RoleId, ScopeTeam) VALUES (900, 1, @team);
                INSERT INTO StaffEmployees (FullName) VALUES ('Employé de ' || @team);
                INSERT INTO StaffPostings (EmployeeId, ValidFrom, Team, Function, CreatedBy, CreatedAt) VALUES (last_insert_rowid(), '2026-01-01', @team, 'Conducteur', 'x', '2026-01-01');
                INSERT INTO AttendanceSheets (ProductionDate, ShiftId, Team, Status, CreatedBy, CreatedAt) VALUES ('2026-11-10 00:00:00', 1, @team, 'Valide', 'x', '2026-01-01');
                INSERT INTO AttendanceLines (SheetId, EmployeeId, FullName, Function, HomeTeam, Status) VALUES (1, 1, 'E', 'Conducteur', @team, 'Present');
                INSERT INTO AttendancePermutations (ProductionDate, EmployeeA, NameA, TeamA, ShiftA, EmployeeB, NameB, TeamB, ShiftB, CreatedBy, CreatedAt)
                    VALUES ('2026-11-10', 1, 'a', @team, 1, 2, 'b', 'Equipe A', 2, 'x', '2026-01-01');
                INSERT INTO WasteEntries (Kind, ProductionDate, ShiftId, Team, Sector, Quantity, Unit, Reason, Status, CreatedBy, CreatedAt)
                    VALUES ('Emballage', '2026-11-10', 1, @team, 'Couscous', 1, 'kg', 'r', 'Valide', 'x', '2026-01-01');
                INSERT INTO PlanStopQualifications (MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode, IsManual, CreatedAt)
                    VALUES ('PC01', '2026-11-10', '2026-11-10', '2026-11-10', 1, @team, 'X', 0, '2026-11-10');", new { team });
        // The connection goes back to the pool.
        c.Execute("PRAGMA foreign_keys = ON");
    }

    private static long Named(IDbConnectionFactory f, string team, (string Table, string Column)[] columns)
    {
        using var c = Open(f);
        return columns.Sum(x => c.ExecuteScalar<long>($"SELECT COUNT(*) FROM {x.Table} WHERE {x.Column} = @team", new { team }));
    }

    private static long Named(TestApp app, string team) => Named(app.AppData, team, TeamRenames.ApplicationColumns);

    [Fact]
    public void Every_team_column_of_the_schema_is_renamed()
    {
        using var app = new TestApp();
        using var c = Open(app.AppData);
        var schema = c.Query<string>("SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name")
            .SelectMany(t => c.Query<string>($"SELECT name FROM pragma_table_info('{t}')").Where(n => n.Contains("Team")).Select(n => (t, n)))
            .Order().ToList();
        Assert.Equal(schema, TeamRenames.ApplicationColumns.Order().ToList());
    }

    [Fact]
    public async Task The_data_follows_the_new_name()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        Fill(app);
        var site = new SharedSettingsTests.Site(app, live);
        var editor = await site.OpenAsync();
        var (a, b) = (Named(app, "Equipe A"), Named(app, "Equipe B"));
        editor.TeamNames[3] = "Equipe Alpha";
        Assert.Null(editor.Validate());

        var preview = Assert.Single(await editor.RenamesAsync());
        Assert.Equal("1 compte, 1 employé, 1 feuille de pointage, 1 ligne de pointage, 2 permutations, 1 saisie de déchets, 1 arrêt qualifié",
            RenamePreview.List(preview.Moves));
        Assert.Empty(preview.AlreadyThere);
        Assert.True((await editor.SaveAsync(Amel)).Ok);

        Assert.Equal((0, a, b), (Named(app, "Equipe A"), Named(app, "Equipe Alpha"), Named(app, "Equipe B")));
        Assert.Contains("Equipe Alpha", new TeamScheduleService(site.Settings).TeamNames);
        // Its postes too, the past included.
        Assert.Equal("Equipe Alpha", site.Settings.TeamRotation.TeamOn(new DateTime(2026, 11, 1), 3));
        Assert.Contains(await app.AuditAsync(), e => (e.OldValue, e.NewValue) == ("Equipe A", "Equipe Alpha"));
    }

    // An earlier version renamed only the setting: giving the first name
    // back brings both halves together, unless a poste has two sheets.
    [Fact]
    public async Task A_team_joins_the_data_of_its_former_name()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        Fill(app);
        using (var c = Open(app.AppData))
            c.Execute("UPDATE AttendanceSheets SET Team = 'Ancienne', ShiftId = 2 WHERE Team = 'Equipe A'; UPDATE WasteEntries SET Team = 'Ancienne' WHERE Team = 'Equipe A'");
        var editor = await new SharedSettingsTests.Site(app, live).OpenAsync();
        editor.TeamNames[3] = "Ancienne";
        Assert.Equal("1 feuille de pointage, 1 saisie de déchets", RenamePreview.List(Assert.Single(await editor.RenamesAsync()).AlreadyThere));
        Assert.True((await editor.SaveAsync(Amel)).Ok);
        Assert.Equal(0, Named(app, "Equipe A"));

        editor.TeamNames[1] = "Rouge";
        using (var c = Open(app.AppData))
            c.Execute("INSERT INTO AttendanceSheets (ProductionDate, ShiftId, Team, Status, CreatedBy, CreatedAt) VALUES ('2026-11-10 00:00:00', 1, 'Rouge', 'Valide', 'x', '2026-01-01')");
        var ex = await Assert.ThrowsAsync<RuleViolationException>(editor.RenamesAsync);
        Assert.Contains("1 poste a déjà une feuille", ex.Message);
        // Forced through: the unique index refuses, and nothing at all is changed.
        var failed = await editor.SaveAsync(Amel);
        Assert.False(failed.Ok);
        Assert.Contains("Rien n'a été enregistré", failed.Message);
        Assert.Equal(1, Named(app, "Rouge"));
        Assert.Equal("Rouge", editor.TeamNames[1]);
        Assert.Contains("Equipe B", (await new SharedSettingsTests.Site(app, live).OpenAsync()).TeamNames);
    }

    [Fact]
    public async Task While_PCs_run_2_0_both_databases_follow()
    {
        using var app = new TestApp();
        using var live = new LiveDb(withLegacyTables: true);
        using (var c0 = Open(live.Factory))
            c0.Execute("UPDATE AppSharedSettings SET Json = @json", new { json = SharedSettings.Serialize(new AppSettings()) });
        Fill(app);
        var editor = await new SharedSettingsTests.Site(app, live).OpenAsync();
        editor.TeamNames[3] = "Equipe Alpha";
        var preview = Assert.Single(await editor.RenamesAsync());
        Assert.Contains("2 arrêts qualifiés", RenamePreview.List(preview.Moves));
        Assert.True((await editor.SaveAsync(Amel)).Ok);
        Assert.Equal((0, 0), (Named(app, "Equipe A"), Named(live.Factory, "Equipe A", TeamRenames.ProductionColumns)));
        Assert.Equal(1, Named(live.Factory, "Equipe Alpha", TeamRenames.ProductionColumns));
        using var c = Open(live.Factory);
        Assert.Equal(8, c.ExecuteScalar<long>("SELECT Version FROM AppSharedSettings"));
        Assert.Contains(await app.AuditAsync(), e => e.NewValue == "Equipe Alpha");
    }

    // The application database refuses at the very last moment: the
    // production one, already committed, is put back.
    [Fact]
    public async Task A_refusal_of_the_second_database_puts_the_first_one_back()
    {
        using var app = new TestApp();
        using var live = new LiveDb(withLegacyTables: true);
        using (var c0 = Open(live.Factory))
            c0.Execute("UPDATE AppSharedSettings SET Json = @json", new { json = SharedSettings.Serialize(new AppSettings()) });
        Fill(app);
        using (var c = Open(app.AppData))
            c.Execute(@"CREATE TABLE Parent (Id INTEGER PRIMARY KEY);
                CREATE TABLE Child (Id INTEGER REFERENCES Parent(Id) DEFERRABLE INITIALLY DEFERRED);
                CREATE TRIGGER BreakCommit AFTER UPDATE OF ScopeTeam ON UserRoles BEGIN INSERT INTO Child VALUES (99); END;");
        using (var c = Open(live.Factory))
            c.Execute("INSERT INTO PlanStopQualifications (Id, Team) VALUES (6, 'Equipe Alpha')");
        var before = Named(app, "Equipe A");
        var editor = await new SharedSettingsTests.Site(app, live).OpenAsync();
        editor.TeamNames[3] = "Equipe Alpha";
        var failed = await editor.SaveAsync(Amel);
        Assert.False(failed.Ok);
        Assert.Contains("tout a été remis comme avant", failed.Message);
        Assert.Equal(before, Named(app, "Equipe A"));
        Assert.Equal((1, 1), (Named(live.Factory, "Equipe A", TeamRenames.ProductionColumns), Named(live.Factory, "Equipe Alpha", TeamRenames.ProductionColumns)));
        Assert.DoesNotContain("Equipe Alpha", (await new SharedSettingsTests.Site(app, live).OpenAsync()).TeamNames);
        Assert.DoesNotContain(await app.AuditAsync(), e => e.NewValue == "Equipe Alpha");
    }

    [Fact]
    public async Task The_desktop_window_cannot_rename_a_team_alone()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new SharedSettingsTests.Site(app, live);
        var editor = await site.OpenAsync();
        editor.StopThreshold = "6";
        await editor.SaveAsync(Amel);
        var snapshot = SharedSettings.Serialize(site.Settings);
        site.Settings.TeamRotation.TeamNames = new[] { "W", "X", "Y", "Z" };
        site.Settings.StopThresholdMinutes = 7;
        var saved = await site.Sync.PushAsync(snapshot);
        Assert.Equal(SharedSaveOutcome.Saved, saved.Outcome);
        Assert.Contains("site SPIGA Suivi Production", saved.Message);
        Assert.Equal(("Equipe D", 7), (site.Settings.TeamRotation.TeamNames[0], site.Settings.StopThresholdMinutes));
    }
}
