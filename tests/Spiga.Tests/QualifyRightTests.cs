using Dapper;
using Spiga.Core.Security;
using Spiga.Data;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// Qualifying the stops is a right of its own: a chef d'équipe holds it over
// the own team, without the planning board (version 14 of the database).
public class QualifyRightTests
{
    // As on a site still in version 13: the right does not exist.
    private static async Task BackTo13Async(TestApp app)
    {
        using var c = await app.Db.OpenAsync();
        await c.ExecuteAsync("DELETE FROM SchemaVersion WHERE Version = 14; DELETE FROM RoleGrants WHERE Permission = 'maintenance:qualifier'");
    }

    private static async Task<Role> MakeAsync(TestApp app, Actor admin, string name, params string[] rights)
    {
        var role = await app.Admin.CreateRoleAsync(admin, name, "", null);
        await app.Admin.UpdateRoleAsync(admin, role.Id, new RoleChange(name, "", true, new PermissionSet(rights), Array.Empty<int>()));
        return role;
    }

    [Fact]
    public void The_chef_template_qualifies_and_does_not_plan()
    {
        var chef = new PermissionSet(RoleTemplates.All.Single(t => t.Code == "chef-equipe").Permissions);
        Assert.True(chef.Has(Perm.View(Modules.Maintenance)));
        Assert.True(chef.Has(Perm.QualifierArrets));
        Assert.False(chef.Has(Perm.PlanifierArrets));
        Assert.False(chef.Has("maintenance:valider"));
        var maintenance = new PermissionSet(RoleTemplates.All.Single(t => t.Code == "resp-maintenance").Permissions);
        Assert.True(maintenance.Has(Perm.QualifierArrets) && maintenance.Has(Perm.PlanifierArrets));
        // Nobody else changes.
        Assert.Equal(new[] { "chef-equipe", "resp-maintenance" },
            RoleTemplates.All.Where(t => t.Permissions.Contains(Perm.QualifierArrets)).Select(t => t.Code));
    }

    [Fact]
    public async Task The_chef_opens_the_stop_screens_and_not_the_planning()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        Assert.True(NativePages.IsAllowed(chef, NativePage.Stops));
        Assert.True(NativePages.IsAllowed(chef, NativePage.StopStatistics));
        Assert.True(NativePages.IsAllowed(chef, NativePage.StopQualification));
        Assert.False(NativePages.IsAllowed(chef, NativePage.StopPlanning));
        Assert.DoesNotContain(ModuleCatalog.Navigation.Where(n => n.IsOpenTo(chef.Can)), n => n.Key == "planification");
        Assert.Contains(ModuleCatalog.Navigation.Where(n => n.IsOpenTo(chef.Can)), n => n.Key == "qualification");
    }

    [Fact]
    public async Task Upgrading_gives_the_right_to_the_chefs_and_to_those_who_had_it()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        // The chef role renamed and stripped, as version 13 had it.
        var chef = await app.RoleAsync("chef-equipe");
        await app.Admin.UpdateRoleAsync(admin, chef.Id, new RoleChange("Chef de poste", "", true,
            new PermissionSet(new[] { Perm.TableauDetaille, Perm.PointageSaisir }), Array.Empty<int>()));
        var maintenance = await app.RoleAsync("resp-maintenance");
        var copy = await MakeAsync(app, admin, "Chef de nuit", Perm.PointageSaisir, Perm.DechetsValider);
        var several = await MakeAsync(app, admin, "Chef d'atelier", Perm.PointageSaisir, Perm.DechetsValider, Perm.EquipesMultiples);
        var planner = await MakeAsync(app, admin, "Planificateur", Perm.PlanifierArrets);
        var reader = await MakeAsync(app, admin, "Lecteur", Perm.View(Modules.Maintenance));
        await BackTo13Async(app);
        var before = (await app.Roles.ListAsync()).ToDictionary(r => r.Id, r => r.Permissions);

        await new Migrator(app.Db).MigrateAsync();

        var after = (await app.Roles.ListAsync()).ToDictionary(r => r.Id, r => r.Permissions);
        string[] Added(int id) => after[id].Keys.Except(before[id].Keys).Order().ToArray();
        // Never a right less.
        Assert.All(before, r => Assert.Empty(r.Value.Keys.Except(after[r.Key].Keys)));
        Assert.Equal(new[] { Perm.QualifierArrets, Perm.View(Modules.Maintenance) }, Added(chef.Id));
        Assert.Equal(new[] { Perm.QualifierArrets, Perm.View(Modules.Maintenance) }, Added(copy.Id));
        Assert.Equal(new[] { Perm.QualifierArrets }, Added(maintenance.Id));
        Assert.Equal(new[] { Perm.QualifierArrets }, Added(planner.Id));
        Assert.Empty(Added(several.Id));
        Assert.Empty(Added(reader.Id));
        foreach (var code in new[] { "direction", "resp-production", "operateur", "resp-qualite", "resp-rh", "ecran-dashboard", "ecran-tv" })
            Assert.Empty(Added((await app.RoleAsync(code)).Id));
        Assert.False(after[chef.Id].Has(Perm.PlanifierArrets));

        // Run again (a restored copy, a failed start): nothing twice, no error.
        using (var c = await app.Db.OpenAsync())
            await c.ExecuteAsync("DELETE FROM SchemaVersion WHERE Version = 14");
        await new Migrator(app.Db).MigrateAsync();
        Assert.All(await app.Roles.ListAsync(), r => Assert.True(r.Permissions.SameAs(after[r.Id])));
    }

    [Fact]
    public async Task A_site_without_the_templates_upgrades_too()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync(templates: false);
        await BackTo13Async(app);
        await new Migrator(app.Db).MigrateAsync();
        using var c = await app.Db.OpenAsync();
        Assert.Equal(14, await c.ExecuteScalarAsync<long>("SELECT MAX(Version) FROM SchemaVersion WHERE Version <= 14"));
    }

    [Fact]
    public async Task Upgrading_lets_the_chefs_export_and_nobody_else()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        // As version 14 left them, one role stripped by an administrator since.
        var copy = await MakeAsync(app, admin, "Chef de nuit", Perm.PointageSaisir, Perm.DechetsValider, Perm.View(Modules.Maintenance), Perm.QualifierArrets);
        var blind = await MakeAsync(app, admin, "Chef sans arrêts", Perm.PointageSaisir, Perm.DechetsValider);
        var several = await MakeAsync(app, admin, "Chef d'atelier", Perm.PointageSaisir, Perm.DechetsValider, Perm.View(Modules.Maintenance), Perm.EquipesMultiples);
        var chef = await app.RoleAsync("chef-equipe");
        using (var c = await app.Db.OpenAsync())
            await c.ExecuteAsync("DELETE FROM SchemaVersion WHERE Version = 18; DELETE FROM RoleGrants WHERE Permission = 'maintenance:exporter' AND RoleId = @Id", new { chef.Id });
        var before = (await app.Roles.ListAsync()).ToDictionary(r => r.Id, r => r.Permissions);

        for (var run = 0; run < 2; run++)
        {
            await new Migrator(app.Db).MigrateAsync();
            Assert.All(await app.Roles.ListAsync(), r =>
            {
                Assert.Empty(before[r.Id].Keys.Except(r.Permissions.Keys));
                Assert.Equal(r.Id == chef.Id || r.Id == copy.Id ? new[] { "maintenance:exporter" } : Array.Empty<string>(),
                    r.Permissions.Keys.Except(before[r.Id].Keys));
            });
            using var c = await app.Db.OpenAsync();
            await c.ExecuteAsync("DELETE FROM SchemaVersion WHERE Version = 18; ");
        }
        Assert.DoesNotContain(await app.Roles.ListAsync(), r => (r.Id == blind.Id || r.Id == several.Id) && r.Permissions.Has("maintenance:exporter"));
    }

    // A script added under a number passed over (0015 merged after 0018).
    [Fact]
    public async Task A_database_already_at_18_still_gets_a_lower_version_it_never_ran()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        using (var c = await app.Db.OpenAsync())
            await c.ExecuteAsync("DELETE FROM SchemaVersion WHERE Version = 14");
        var migrator = new Migrator(app.Db);
        Assert.Equal(1, await migrator.MigrateAsync());
        Assert.Null(migrator.Warning);
    }

    // « Fiche des arrêts (PDF) » of a chef d'équipe: the own team's stops,
    // whatever is asked for or handed to the service.
    [Fact]
    public async Task A_chef_exports_the_stops_of_the_own_team_and_no_other()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var planning = new PlanningRepository(app.AppData, live.Factory);
        var today = app.Clock.Now.Date;
        foreach (var (machine, hour, shift, team) in new[] { ("PC01", 9, 1, "Equipe B"), ("CC01", 8, 1, "Equipe B"), ("CC01", 15, 2, "Equipe A"), ("PC01", 16, 2, "Equipe C") })
            await planning.SaveQualificationAsync(new StopQualification
            {
                MachineId = machine, StopStart = today.AddHours(hour), StopEnd = today.AddHours(hour).AddMinutes(20), ShiftDate = today, ShiftId = shift, Team = team, CauseCode = "MECA",
            });
        var settings = new AppSettings();
        var service = new StopListService(live.Factory, app.Options, settings, new TeamScheduleService(settings), app.Clock);
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        Assert.True(NativePages.Access(chef, NativePage.Stops).CanExport);

        var all = (await service.SearchAsync(admin, new StopsFilter(today, today))).Stops;
        Assert.Equal(4, all.Count);
        // Another team asked for in the filter: the own team's all the same.
        var mine = (await service.SearchAsync(chef, new StopsFilter(today, today, Team: "Equipe A"))).Stops;
        Assert.Equal(new[] { "Equipe B", "Equipe B" }, mine.Select(s => s.Team));
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(await service.SheetAsync(chef, mine), 0, 4));

        // One stop of another team among them: no sheet at all.
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SheetAsync(chef, mine.Append(all.First(s => s.Team == "Equipe A")).ToList()));
        await service.SheetAsync(admin, all);
        // Another line, for a chef of one sector.
        var couscous = await app.UserAsync(admin, "chef.cc", "chef-equipe", new DataScope(new[] { Spiga.Core.Plant.Sectors.Couscous }, "Equipe B", Array.Empty<string>()));
        await service.SheetAsync(couscous, mine.Where(s => s.MachineId == "CC01").ToList());
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SheetAsync(couscous, mine));
        // Seeing the page is not enough.
        var reader = await MakeAsync(app, admin, "Lecteur", Perm.View(Modules.Maintenance));
        var sees = await app.UserAsync(admin, "lecteur", TestApp.As(reader, TestApp.Team("Equipe B")));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SheetAsync(sees, mine));
    }
}
