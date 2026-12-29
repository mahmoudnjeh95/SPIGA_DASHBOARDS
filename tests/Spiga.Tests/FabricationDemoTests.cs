using Spiga.Core.Security;
using Spiga.Core.Plant;
using Spiga.UI.Demo;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// The simulated production lines of the demonstration site.
public class FabricationDemoTests
{
    private sealed class At(DateTime local) : TimeProvider
    {
        public DateTime Local = local;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(DateTime.SpecifyKind(Local, DateTimeKind.Local)).ToUniversalTime();
    }

    private static List<(string, int, double, double, double, string)> Figures(FabricationDemo demo)
        => demo.Postes(demo.Today, demo.Today).Select(p => (p.Line.Id, p.ShiftId, p.Tonnes, p.WasteKg, p.StopMinutes, p.OrderNo)).ToList();

    private static readonly DateTime Now = new(2026, 12, 29, 10, 17, 0);

    [Fact]
    public void Same_figures_for_everyone_and_they_only_grow()
    {
        var clock = new At(Now);
        FabricationDemo a = new(clock), b = new(clock);
        Assert.Equal(Figures(a), Figures(b));
        var before = a.Postes(a.Today, a.Today).Sum(p => p.Tonnes);
        clock.Local = Now.AddHours(1);
        Assert.True(a.Postes(a.Today, a.Today).Sum(p => p.Tonnes) > before);
    }

    [Fact]
    public void Figures_are_plausible_over_two_weeks_and_never_in_the_future()
    {
        var clock = new At(Now);
        var demo = new FabricationDemo(clock);
        for (var h = 0; h < 14 * 24; h += 5)
        {
            clock.Local = Now.AddHours(h);
            foreach (var line in demo.Lines)
            {
                var live = demo.Live(line.Id);
                Assert.True(live.Since <= demo.Now && live.Poste.Tonnes >= 0);
            }
            Assert.All(demo.Stops(demo.Today.AddDays(-1), demo.Today), s => Assert.True(s.Start < demo.Now && (s.End ?? demo.Now) <= demo.Now));
        }
        foreach (var line in demo.Lines)
        {
            var kpi = FabKpi.Of(demo.Postes(demo.Today.AddDays(-14), demo.Today.AddDays(-1), line.Id));
            Assert.InRange(kpi.Trs!.Value, 70, 95);
            Assert.InRange(kpi.Humidity!.Value, 11, 13);
            Assert.Equal(kpi.Trs.Value, kpi.Dispo!.Value * kpi.Perf!.Value * kpi.Qualite!.Value / 10000, 1);
        }
        Assert.NotEmpty(demo.Orders());
        Assert.Equal(3, demo.Forecasts().Count);
    }

    [Fact]
    public void The_preview_screens_are_kept_for_the_demonstration_site()
        => Assert.Equal(10, ModuleCatalog.Navigation.Count(n => n.DemoOnly));

    // ---------- two ateliers, two sets of people ----------

    private static Actor Someone(string role, string? team = null, string login = "u")
    {
        var permissions = RoleTemplates.All.Concat(RoleTemplates.Demo).Where(t => t.Code == role).SelectMany(t => t.Permissions).ToArray();
        Assert.NotEmpty(permissions);
        return new Actor(new AppUser { Id = 9, Login = login, DisplayName = login }, new[]
        {
            new Actor.Grant(new Role { Code = role, Name = role, Permissions = new PermissionSet(permissions) },
                new RoleAssignment { RoleName = role, Scope = DataScope.Of(team, Array.Empty<Platform>()) }),
        });
    }

    [Fact]
    public void Teams_follow_the_rotation_of_the_conditionnement_with_other_people()
    {
        for (var day = Now.Date; day < Now.Date.AddDays(16); day = day.AddDays(1))
            {
            var teams = Shifts.All.Select(s => FabTeams.On(day, s)).ToList();
            Assert.Equal(Shifts.All.Select(s => new AppSettings().TeamRotation.TeamOn(day, s)), teams);
            Assert.Equal(3, teams.Intersect(FabTeams.All).Count());
        }
        Assert.All(FabPeople.All, p => Assert.StartsWith("F-", p.Matricule));
        foreach (var team in FabTeams.All)
        {
            var next = FabTeams.Next(team, Now);
            Assert.Equal(team, FabTeams.On(next.Day, next.Shift));
        }
    }

    [Fact]
    public void Causes_of_the_fabrication_are_its_own()
    {
        var packaging = StopCauses.All.Select(c => c.Code).ToHashSet();
        Assert.DoesNotContain(FabCauses.All, c => packaging.Contains(c.Code));
        Assert.All(Ateliers.All, a => Assert.NotEmpty(FabCauses.For(a)));
    }

    [Fact]
    public void Only_the_team_of_the_poste_writes_on_it()
    {
        var demo = new FabricationDemo(new At(Now));
        var stop = demo.Stops(demo.Today.AddDays(-1), demo.Today).First();
        var cause = FabCauses.For(demo.Line(stop.LineId).Atelier).First().Code;
        var other = FabTeams.All.First(t => t != stop.Team);
        foreach (var refused in new[] { Someone("operateur", stop.Team), Someone("chef-equipe", stop.Team), Someone("resp-conditionnement"), Someone("direction"), Someone("chef-fabrication", other) })
            Assert.Throws<AccessDeniedException>(() => demo.Qualify(refused, stop, cause));
        demo.Qualify(Someone("conducteur-fabrication", stop.Team), stop, cause);
        demo.Qualify(Someone("resp-maintenance"), stop, cause);
        Assert.Throws<AccessDeniedException>(() => demo.SetPresence(Someone("chef-equipe", demo.Team(demo.Today, 1)), demo.Today, 1, "F-101", FabPresence.Absent));
        Assert.Throws<AccessDeniedException>(() => demo.AddAction(Someone("operateur", "Equipe A"), "Daily", "x", "y", demo.Today));
        Assert.Throws<AccessDeniedException>(() => demo.AddAction(Someone("direction"), "Daily", "x", "y", demo.Today));
    }

    [Fact]
    public void Nobody_validates_the_sheet_they_sent()
    {
        var demo = new FabricationDemo(new At(Now));
        var day = demo.Today.AddDays(-1);
        var team = demo.Team(day, 3);
        void Send(Actor who, bool validate) => demo.SaveSheet(who, "FCC1", day, 3, 18, 200, 11.8, "", validate);
        var chef = Someone("chef-fabrication", team, "chef");
        Send(chef, false);
        Assert.Throws<RuleViolationException>(() => Send(chef, true));
        Send(Someone("resp-fabrication", login: "resp"), true);
        Assert.Equal(FabSheetState.Validee, demo.Poste("FCC1", day, 3)!.Sheet);
    }

    [Theory]
    [InlineData("direction", true, true, true, false)]
    [InlineData("resp-production", true, true, true, true)]
    [InlineData("resp-fabrication", true, false, true, true)]
    [InlineData("chef-fabrication", true, false, false, true)]
    [InlineData("conducteur-fabrication", true, false, false, true)]
    [InlineData("resp-conditionnement", false, true, false, false)]
    [InlineData("chef-equipe", false, true, false, false)]
    [InlineData("operateur", false, true, false, false)]
    public void Each_role_opens_its_own_atelier(string role, bool fabrication, bool packaging, bool pilotage, bool types)
    {
        var actor = Someone(role);
        Assert.Equal((fabrication, packaging, pilotage, types), (actor.Can(Perm.View(Modules.Fabrication)), actor.Can(Perm.View(Modules.Conditionnement)),
            actor.Can(Perm.View(Modules.Pilotage)), actor.Can(Perm.FabSaisir)));
    }

    // The manager of the conditionnement plans on what the lines make, without
    // the people of the fabrication.
    [Fact]
    public void The_conditionnement_sees_what_is_coming_and_nothing_else_of_the_fabrication()
    {
        var actor = Someone("resp-conditionnement");
        Assert.Equal(new[] { "a-conditionner" }, ModuleCatalog.Menu(true).Where(n => n.DemoOnly && n.IsOpenTo(actor.Can)).Select(n => n.Key));

        var demo = new FabricationDemo(new At(Now));
        Assert.Equal(Ateliers.All, demo.Supply().Select(s => s.Silo.Atelier));
        Assert.All(demo.Supply(), s => Assert.True(s.MadeT >= 0 && s.ComingT >= 0 && s.Silo.Percent is > 0 and < 100));
        var plan = demo.Plan(5);
        Assert.Equal(5 * demo.Lines.Count, plan.Count);
        // What is planned today is what the lines make today.
        Assert.All(demo.Lines, l => Assert.Equal(demo.Live(l.Id).Poste.Article, plan.First(p => p.Line == l).Article));
        Assert.Contains(plan, p => p.Changes);
    }

    [Fact]
    public void The_live_site_offers_nothing_of_the_demonstration()
    {
        Assert.Same(ModuleCatalog.Navigation, ModuleCatalog.Menu(false));
        Assert.DoesNotContain(ModuleCatalog.Offered(false), m => m.DemoOnly);
        Assert.DoesNotContain(RoleTemplates.All, t => t.Code.Contains("fabrication") || t.Code == "resp-conditionnement");
        var modules = ModuleCatalog.All.Where(m => m.DemoOnly).Select(m => m.Key).ToHashSet();
        Assert.DoesNotContain(RoleTemplates.All.SelectMany(t => t.Permissions), p => modules.Contains(p.Split(':')[0]));
    }
}
