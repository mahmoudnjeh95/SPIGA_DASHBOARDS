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
            Assert.InRange(kpi.Trs!.Value, 62, 90);
            Assert.InRange(kpi.Humidity!.Value, 11, 13);
            Assert.Equal(kpi.Trs.Value, kpi.Dispo!.Value * kpi.Perf!.Value * kpi.Qualite!.Value / 10000, 1);
        }
        Assert.NotEmpty(demo.Orders());
        Assert.Equal(3, demo.Forecasts().Count);
    }

    [Fact]
    public void The_preview_screens_are_kept_for_the_demonstration_site()
        => Assert.Equal(11, ModuleCatalog.Navigation.Count(n => n.DemoOnly));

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
    public void The_direction_sees_the_machines_in_real_time_on_the_demonstration_only()
    {
        var direction = Someone("direction");
        var entry = ModuleCatalog.DemoNavigation.Single(n => n.Key == "tableau");
        Assert.Equal(ModuleCatalog.ConditionnementGroup, entry.Group);
        Assert.True(entry.IsOpenTo(direction.Can));
        // To look at: no target, no note on the screens, no stop to qualify.
        Assert.All(new[] { Perm.CibleChoisir, Perm.NoteEcran, Perm.QualifierArrets, Perm.FabQualifier }, p => Assert.False(direction.Can(p)));
        Assert.DoesNotContain(Perm.TableauDetaille, RoleTemplates.All.Single(t => t.Code == "direction").Permissions);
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
    public void Lines_of_the_plant_with_their_machines_and_real_targets()
    {
        var demo = new FabricationDemo(new At(Now));
        Assert.Equal(8, demo.Lines.Count);
        Assert.Equal(new[] { "CC1", "CC2", "CC3", "CC4", "PC", "PL" }, demo.Groups.Select(g => g.Id));
        Assert.Equal(new[] { "FPL1", "FPL2" }, demo.Group("PL").Machines.Select(m => m.Id));
        Assert.Equal(new double[] { 75, 50, 87, 53 }, new[] { "CC1", "CC2", "PC", "PL" }.Select(g => demo.Group(g).DayTargetT));
        foreach (var cause in FabCauses.All)
            Assert.All(cause.Ateliers, a => Assert.Contains(FabEquipment.Of(a), e => e.Name == FabEquipment.OfCause(a, cause.Code, 7)));
    }

    [Fact]
    public void A_declared_stop_is_a_stop_everywhere_until_the_restart()
    {
        var clock = new At(Now);
        var demo = new FabricationDemo(clock);
        var shift = Shifts.At(Now);
        var team = demo.Team(demo.Today, shift);
        var line = demo.Lines.First(l => demo.Live(l.Id).Running).Id;
        var equipment = FabEquipment.Of(demo.Line(line).Atelier)[1].Name;
        var operatorOnDuty = Someone("conducteur-fabrication", team);
        foreach (var refused in new[] { Someone("operateur", team), Someone("direction"), Someone("conducteur-fabrication", FabTeams.All.First(t => t != team)) })
            Assert.Throws<AccessDeniedException>(() => demo.DeclareStop(refused, line, equipment, null));
        Assert.Throws<RuleViolationException>(() => demo.DeclareStop(operatorOnDuty, line, "Peseuse", null));

        var stopped = demo.Poste(line, demo.Today, shift)!.StopMinutes;
        demo.DeclareStop(operatorOnDuty, line, equipment, null);
        Assert.Throws<RuleViolationException>(() => demo.DeclareStop(operatorOnDuty, line, equipment, null));
        clock.Local = Now.AddMinutes(20);
        var live = demo.Live(line);
        Assert.False(live.Running);
        Assert.Equal((equipment, Now), (live.Stop!.Equipment, live.Since));
        Assert.Equal(FabState.Arret, demo.Machines(live).Single(m => m.Equipment.Name == equipment).State);
        Assert.Equal(4, demo.Machines(live).Count(m => m.State == FabState.Attente));
        Assert.Equal(stopped + 20, demo.Poste(line, demo.Today, shift)!.StopMinutes, 3);

        demo.Restart(operatorOnDuty, line);
        clock.Local = Now.AddMinutes(21);
        var ended = demo.Stops(demo.Today, demo.Today, line).Single(s => s.Start == Now);
        Assert.Equal((Now.AddMinutes(20), null, team), (ended.End!.Value, ended.CauseCode, ended.Team));
        // Never two stops of one line at the same time.
        clock.Local = Now.AddDays(1);
        var all = demo.Stops(demo.Today.AddDays(-3), demo.Today, line).OrderBy(s => s.Start).ToList();
        Assert.All(all.Zip(all.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start));
    }

    [Fact]
    public void A_simulated_stop_can_be_restarted_and_a_planned_one_comes_at_its_time()
    {
        var clock = new At(Now);
        var demo = new FabricationDemo(clock);
        while (demo.Lines.All(l => demo.Live(l.Id).Running))
            clock.Local = clock.Local.AddMinutes(3);
        var line = demo.Lines.First(l => !demo.Live(l.Id).Running).Id;
        demo.Restart(Someone("resp-fabrication"), line);
        Assert.True(demo.Live(line).Running);

        var at = Shifts.Start(demo.Today.AddDays(2), 1).AddHours(2);
        var chef = Someone("chef-fabrication", demo.Team(demo.Today.AddDays(2), 1));
        Assert.Throws<AccessDeniedException>(() => demo.PlanStop(Someone("conducteur-fabrication", chef.Team), "FPL2", "Décanneuse", at, 60, "F_NETT"));
        Assert.Throws<RuleViolationException>(() => demo.PlanStop(chef, "FPL2", "Décanneuse", at.AddHours(5.5), 60, "F_NETT"));
        demo.PlanStop(chef, "FPL2", "Décanneuse", at, 60, "F_NETT");
        Assert.Contains(demo.PlannedStops("FPL2"), p => p.Start == at && p.Equipment == "Décanneuse");
        clock.Local = at.AddMinutes(10);
        Assert.Equal(FabState.Planifie, demo.Machines(demo.Live("FPL2")).Single(m => m.Equipment.Name == "Décanneuse").State);
        clock.Local = at.AddMinutes(61);
        Assert.DoesNotContain(demo.Stops(demo.Today, demo.Today, "FPL2"), s => s.Start == at && s.End == null);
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

    // ---------- Daily, humidity, energy ----------

    [Fact]
    public void The_daily_sheet_gives_every_finished_day_and_a_weighted_month()
    {
        var fab = new FabricationDemo(new At(Now));
        var days = DailySheet.Days(fab, new DateTime(2026, 12, 1), fab.Today.AddDays(-1));
        var rows = DailySheet.Rows(fab);
        Assert.Equal(28, days.Count);
        Assert.Equal(new[] { DailySheet.Safety, DailySheet.Output, DailySheet.Quality, DailySheet.Energy, DailySheet.Means }, rows.Select(r => r.Group).Distinct());
        Assert.All(rows, r => Assert.All(days, d => Assert.NotNull(r.Of(new[] { d }))));
        var total = rows.Single(r => r.Name == "Total fabriqué");
        Assert.Equal(days.Sum(d => total.Of(new[] { d })!.Value), total.Of(days)!.Value, 6);
        var energy = days.SelectMany(d => d.Energy).ToList();
        Assert.Equal(energy.Sum(e => e.Kwh) / energy.Sum(e => e.Tonnes), rows.Single(r => r.Name == "Électricité par tonne").Of(days)!.Value, 6);
        // A quantity of the month is judged on the month, not on one day.
        Assert.Equal(PilotLevel.Rouge, total.Level(total.Of(new[] { days[0] }), days.Count));
    }

    [Theory]
    [InlineData(12.5, PilotLevel.Vert)]
    [InlineData(12.6, PilotLevel.Orange)]
    [InlineData(12.7, PilotLevel.Orange)]
    [InlineData(12.8, PilotLevel.Rouge)]
    public void Humidity_is_judged_against_its_limit(double value, PilotLevel level) => Assert.Equal(level, DailySheet.Humidity(value, 12.5));

    [Fact]
    public void Energy_per_tonne_is_plausible_and_a_stop_costs_energy()
    {
        var fab = new FabricationDemo(new At(Now));
        var all = Enumerable.Range(1, 60).Select(i => fab.Today.AddDays(-i)).SelectMany(d => EnergyDemo.Of(d, fab.Postes(d, d))).ToList();
        Assert.InRange(EnergyDemo.KwhPerT(all)!.Value, EnergyDemo.KwhTarget * .93, EnergyDemo.KwhTarget * 1.07);
        Assert.InRange(EnergyDemo.SteamPerT(all)!.Value, EnergyDemo.SteamTarget * .93, EnergyDemo.SteamTarget * 1.07);
        var postes = fab.Postes(fab.Today.AddDays(-1), fab.Today.AddDays(-1));
        var halved = postes.Select(p => p with { Tonnes = p.Tonnes / 2 }).ToList();
        Assert.True(EnergyDemo.KwhPerT(EnergyDemo.Of(fab.Today.AddDays(-1), halved)) > EnergyDemo.KwhPerT(EnergyDemo.Of(fab.Today.AddDays(-1), postes)));
        Assert.Null(EnergyDemo.KwhPerT(EnergyDemo.Of(fab.Today, Array.Empty<FabPoste>())));
    }

    [Fact]
    public void The_daily_opens_in_excel_with_figures_that_are_numbers()
    {
        var fab = new FabricationDemo(new At(Now));
        var days = DailySheet.Days(fab, new DateTime(2026, 12, 1), fab.Today.AddDays(-1));
        var rows = DailySheet.Rows(fab);
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(DailyExcel.Bytes(rows, days, days,
            DailyReview.Of(fab, days.TakeLast(7).ToList()), fab.Actions(), Now)));
        Assert.Equal(new[] { "Décider", "Hier", "Demain", "Mois", "Historique", "Actions" }, book.Worksheets.Select(s => s.Name));
        var at = rows.ToList().FindIndex(r => r.Name == "Total fabriqué") + 5;
        Assert.Equal(Math.Round(days.Sum(d => d.Kpi().Tonnes)), book.Worksheet("Historique").Cell(at, 5 + days.Count).GetDouble());
        // Yesterday's total, under the six lines and the two rows of titles.
        Assert.Equal(Math.Round(days[^1].Kpi().Tonnes, 1), book.Worksheet("Hier").Cell(9, 2).GetDouble(), 1);
    }

    [Fact]
    public void The_daily_review_is_never_green_when_a_sheet_is_missing()
    {
        foreach (var (hour, whole) in new[] { (8, false), (15, true) })
        {
            var fab = new FabricationDemo(new At(Now.Date.AddHours(hour)));
            var review = DailyReview.Of(fab, DailySheet.Days(fab, fab.Today.AddDays(-7), fab.Today.AddDays(-1)));
            var lines = review.Table("Hier").Rows;
            Assert.Equal(new[] { "Ligne CC1", "Ligne CC2", "Ligne CC3", "Ligne CC4", "Ligne PC", "Ligne PL", "Total usine" }, lines.Select(r => r[0].Text));
            Assert.Equal(!whole, lines.Any(r => r[5].Css == "prov"));
            Assert.Equal(!whole, review.Decisions.Single(d => d.Indicator == "Fiches de poste manquantes").Level != PilotLevel.Vert);
            if (!whole)
                Assert.DoesNotContain(review.Lights, l => l.Name is "Qualité" or "Productivité" && l.Css == "ok");
            Assert.All(review.Tables, t => Assert.All(t.Rows, r => Assert.Equal(t.Heads.Count, r.Count)));
            // The worst first; the lines add up to the plant.
            Assert.Equal(review.Decisions.Select(d => d.Level).OrderByDescending(l => l), review.Decisions.Select(d => d.Level));
            Assert.Equal(lines[^1][1].Value!.Value, lines.SkipLast(1).Sum(r => r[1].Value!.Value), 6);
        }
    }

    [Fact]
    public void The_cogenerator_balances_and_its_meters_are_checked()
    {
        var fab = new FabricationDemo(new At(Now));
        for (var i = 1; i <= 60; i++)
        {
            var day = fab.Today.AddDays(-i);
            var energy = EnergyDemo.Of(day, fab.Postes(day, day));
            var c = fab.Cogen(day, energy);
            Assert.Equal(energy.Sum(e => e.Kwh), c.UsedKwh, 3);
            Assert.InRange(c.Yield!.Value, 70, 90);
            Assert.InRange(c.Autonomy!.Value, 60, 99);
            Assert.InRange(c.Hours, 15, 24);
        }
        var yesterday = fab.Today.AddDays(-1);
        var typed = new CogenDay(yesterday, 10000, 40000, 42000, 5000, 500, 23);
        Assert.Throws<AccessDeniedException>(() => fab.SaveMeters(Someone("direction"), typed));
        Assert.Throws<AccessDeniedException>(() => fab.SaveMeters(Someone("chef-fabrication", "Equipe A"), typed));
        Assert.Throws<RuleViolationException>(() => fab.SaveMeters(Someone("resp-fabrication"), typed with { MadeKwh = 90000 }));
        Assert.Throws<RuleViolationException>(() => fab.SaveMeters(Someone("resp-fabrication"), typed with { Date = fab.Today }));
        fab.SaveMeters(Someone("resp-fabrication"), typed);
        Assert.Equal(44500, fab.Cogen(yesterday, Array.Empty<EnergyDay>()).UsedKwh);
    }

    [Fact]
    public void Humidity_and_energy_are_built_on_the_demonstration_only()
    {
        foreach (var key in new[] { "humidite", "energie" })
        {
            Assert.False(ModuleCatalog.Menu(false).Single(n => n.Key == key).Ready);
            var demo = ModuleCatalog.Menu(true).Single(n => n.Key == key);
            Assert.True(demo.Ready && demo.Route == "pilotage/" + key);
            Assert.True(demo.IsOpenTo(Someone("resp-fabrication").Can) && demo.IsOpenTo(Someone("direction").Can));
            Assert.False(demo.IsOpenTo(Someone("chef-equipe", "Equipe A").Can));
        }
    }
}
