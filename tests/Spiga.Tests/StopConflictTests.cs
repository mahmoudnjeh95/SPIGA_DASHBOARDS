using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// N1: two people on the same stop. One cause per stop, and nobody's cause
// replaced without being shown first.
public class StopConflictTests
{
    private static readonly DateTime Day = new(2026, 11, 17);
    private static readonly DateTime At = Day.AddHours(8);
    private static readonly ChangeAuthor Anne = new("anne", "Anne", "PC-A");
    private static readonly ChangeAuthor Karim = new("karim", "Karim", "PC-K");

    private sealed class Site : IDisposable
    {
        public readonly TestApp App = new(); // 17/11 10:00
        public readonly LiveDb Live = new();
        public Actor Admin = null!;
        public StopQualificationService Service = null!;

        public static async Task<Site> OpenAsync()
        {
            var site = new Site();
            site.Admin = await site.App.SetupAdminAsync();
            var settings = new AppSettings();
            site.Service = new StopQualificationService(site.Live.Factory, site.App.Options, settings, new TeamScheduleService(settings), site.App.Clock);
            return site;
        }

        public PlanningRepository Planning(ChangeAuthor? author = null) => new(App.AppData, Live.Factory) { Author = author ?? Anne };
        public async Task<List<StopQualification>> SavedAsync() => await Planning().GetQualificationsAsync(Day.AddDays(-3), Day.AddDays(3));

        // What a page opened now shows of these stops.
        public async Task<QualBoard> BoardAsync(params QualRow[] rows)
        {
            var saved = await SavedAsync();
            foreach (var r in rows)
                r.Qualification = saved.FirstOrDefault(q => q.MachineId == r.MachineId && q.StopStart == r.Start);
            return new QualBoard { All = rows.ToList() };
        }

        public Task<int> QualifyAsync(ChangeAuthor who, QualBoard board, string cause, IReadOnlyList<QualificationClash>? replace = null, params QualRow[] rows)
            => Service.QualifyAsync(Admin, who, board, rows.Length > 0 ? rows : board.All.Take(1).ToList(), new QualForm(cause), replace);

        public void Dispose()
        {
            App.Dispose();
            Live.Dispose();
        }
    }

    private static QualRow Row(string machine, DateTime start, DateTime end, DateTime? run = null, bool live = false, string team = "Equipe B")
    {
        var (date, shift, _) = Postes.Of(start);
        return new() { MachineId = machine, MachineName = machine, Start = start, End = end, RunStart = run ?? start, ShiftDate = date, ShiftId = shift,
            Team = team, Minutes = (end - start).TotalMinutes, IsLive = live };
    }

    private static StopQualification Cause(DateTime start, DateTime end, string cause = "MECA", string machine = "CC01", bool manual = false)
    {
        var (date, shift, _) = Postes.Of(start);
        return new() { MachineId = machine, StopStart = start, StopEnd = end, ShiftDate = date, ShiftId = shift, Team = "Equipe B", CauseCode = cause, IsManual = manual };
    }

    private static Task<QualificationClashException> Refused(Func<Task> save) => Assert.ThrowsAsync<QualificationClashException>(save);

    [Fact]
    public async Task Saves_at_the_same_instant_leave_one_cause()
    {
        using var site = await Site.OpenAsync();
        await site.Planning().GetQualificationsAsync(Day, Day); // the location is decided once
        for (var round = 0; round < 12; round++)
        {
            var start = Day.AddDays(-1).AddHours(6).AddMinutes(30 * round);
            using var together = new Barrier(6);
            var saves = Enumerable.Range(0, 6).Select(i => Task.Factory.StartNew(async () =>
            {
                var planning = site.Planning(i % 2 == 0 ? Anne : Karim);
                together.SignalAndWait();
                try
                {
                    // The start read a few seconds apart on each page.
                    await planning.SaveQualificationAsync(Cause(start.AddSeconds(i), start.AddMinutes(20), i % 2 == 0 ? "MECA" : "NETT"));
                    return 1;
                }
                catch (QualificationClashException)
                {
                    return 0;
                }
            }, TaskCreationOptions.LongRunning).Unwrap()).ToList();
            Assert.Equal(1, (await Task.WhenAll(saves)).Sum());
        }
        Assert.Equal(12, (await site.SavedAsync()).Count);
    }

    [Fact]
    public async Task The_second_person_is_told_who_gave_which_cause_and_chooses()
    {
        using var site = await Site.OpenAsync();
        QualRow Stop() => Row("CC01", At, At.AddMinutes(20));
        var (first, second) = (await site.BoardAsync(Stop()), await site.BoardAsync(Stop()));
        await site.QualifyAsync(Anne, first, "MECA");

        var clash = Assert.Single((await Refused(() => site.QualifyAsync(Karim, second, "NETT"))).Clashes);
        Assert.Equal(("MECA", "Anne"), (clash.Stored!.CauseCode, clash.By));
        Assert.Null(second.All[0].Qualification);
        Assert.Equal("MECA", Assert.Single(await site.SavedAsync()).CauseCode);

        // Replaced knowingly: still one row, the same one.
        await site.QualifyAsync(Karim, second, "NETT", new[] { clash });
        var saved = Assert.Single(await site.SavedAsync());
        Assert.Equal((clash.Stored.Id, "NETT"), (saved.Id, saved.CauseCode));

        // Anne's page still shows her cause: she is told, not obeyed.
        var back = Assert.Single((await Refused(() => site.QualifyAsync(Anne, first, "ELEC"))).Clashes);
        Assert.Equal(("NETT", "Karim"), (back.Stored!.CauseCode, back.By));
        Assert.Equal("MECA", first.All[0].Qualification!.CauseCode);

        // Changed once more while the window was open: asked again.
        await site.QualifyAsync(Karim, second, "REGLAGE");
        Assert.Equal("REGLAGE", (await Refused(() => site.QualifyAsync(Anne, first, "ELEC", new[] { back }))).Clashes[0].Stored!.CauseCode);
        Assert.Equal("REGLAGE", Assert.Single(await site.SavedAsync()).CauseCode);
    }

    [Fact]
    public async Task One_clash_among_several_ticked_stops_writes_nothing()
    {
        using var site = await Site.OpenAsync();
        QualRow[] Stops() => new[] { Row("CC01", At.AddHours(-1), At), Row("PC01", At, At.AddMinutes(20)), Row("CC01", At.AddMinutes(30), At.AddMinutes(50)) };
        var (first, second) = (await site.BoardAsync(Stops()), await site.BoardAsync(Stops()));
        await site.QualifyAsync(Anne, first, "MECA", null, first.All[1]);
        var refused = await Refused(() => site.QualifyAsync(Karim, second, "NETT", null, second.All.ToArray()));
        Assert.Equal("PC01", Assert.Single(refused.Clashes).Wanted.MachineId);
        Assert.Equal("MECA", Assert.Single(await site.SavedAsync()).CauseCode);
        Assert.All(second.All, r => Assert.Null(r.Qualification));
        // « Garder » leaves the two others ticked.
        Assert.Equal(new[] { false, true, false }, second.All.Select(r => StopQualificationService.Touches(second, r, refused.Clashes)));
        Assert.DoesNotContain(await site.App.AuditAsync(), e => e.UserLogin == "karim");
    }

    [Fact]
    public async Task A_stop_over_two_postes_is_saved_whole_or_not_at_all()
    {
        using var site = await Site.OpenAsync();
        var start = Day.AddDays(-1).AddHours(13);
        QualRow[] Pieces() => new[] { Row("CC01", start, start.AddHours(1)), Row("CC01", start.AddHours(1), start.AddHours(2), run: start, team: "Equipe A") };
        var second = await site.BoardAsync(Pieces());
        await site.Planning().SaveQualificationAsync(Cause(start.AddHours(1), start.AddHours(2)));
        var refused = await Refused(() => site.QualifyAsync(Karim, second, "NETT"));
        Assert.Equal(start.AddHours(1), Assert.Single(refused.Clashes).Stored!.StopStart);
        Assert.Single(await site.SavedAsync());
        Assert.Equal(2, await site.QualifyAsync(Karim, second, "NETT", refused.Clashes));
        Assert.Equal(new[] { "NETT", "NETT" }, (await site.SavedAsync()).Select(q => q.CauseCode));
    }

    [Fact]
    public async Task A_running_stop_whose_end_moved_is_not_a_conflict_and_keeps_its_later_end()
    {
        using var site = await Site.OpenAsync();
        await site.Planning().SaveQualificationAsync(Cause(At, At.AddMinutes(20)));
        var open = await site.BoardAsync(Row("CC01", At, At.AddMinutes(21), live: true));
        // Another page opened meanwhile: the follow-up moves the end.
        var saved = await site.SavedAsync();
        var row = Row("CC01", At, At.AddMinutes(50), live: true);
        row.Qualification = saved[0];
        await StopQualificationService.GiveAutomaticCausesAsync(site.Planning(), new() { row }, saved, Day, Day.AddDays(1), At.AddMinutes(50));
        Assert.Equal(At.AddMinutes(50), (await site.SavedAsync())[0].StopEnd);

        await site.QualifyAsync(Karim, open, "ELEC");
        var after = Assert.Single(await site.SavedAsync());
        Assert.Equal(("ELEC", At.AddMinutes(50)), (after.CauseCode, after.StopEnd));
    }

    [Fact]
    public async Task An_automatic_cause_never_takes_the_place_of_a_persons_nor_the_other_way_unseen()
    {
        using var site = await Site.OpenAsync();
        var start = Day.AddDays(-1).AddHours(13);
        QualRow[] Pieces() => new[] { Row("CC01", start, start.AddHours(1)), Row("CC01", start.AddHours(1), start.AddHours(2), run: start, team: "Equipe A") };
        await site.Planning().SaveQualificationAsync(Cause(start, start.AddHours(1)));
        var form = await site.BoardAsync(Pieces());
        var late = await site.BoardAsync(Pieces());
        var read = late.All.Select(r => r.Qualification).OfType<StopQualification>().ToList();

        // The page of someone else follows the stop into its second poste.
        var other = await site.BoardAsync(Pieces());
        await StopQualificationService.GiveAutomaticCausesAsync(site.Planning(), other.All, await site.SavedAsync(), Day.AddDays(-2), Day, Day);
        var clash = Assert.Single((await Refused(() => site.QualifyAsync(Karim, form, "NETT"))).Clashes);
        Assert.Equal("Suivi automatique des arrêts", clash.By);

        // A third page, read before all this: it shows that cause, and writes none.
        Assert.Equal(0, await StopQualificationService.GiveAutomaticCausesAsync(site.Planning(), late.All, read, Day.AddDays(-2), Day, Day));
        Assert.Equal(clash.Stored!.Id, late.All[1].Qualification!.Id);
        Assert.Equal(2, (await site.SavedAsync()).Count);
    }

    [Fact]
    public async Task Two_stops_side_by_side_are_not_a_conflict()
    {
        using var site = await Site.OpenAsync();
        await site.Planning().SaveQualificationAsync(Cause(At, At.AddMinutes(20)));
        // The first one's end was saved a minute too far while it ran.
        await site.QualifyAsync(Karim, await site.BoardAsync(Row("CC01", At.AddMinutes(19), At.AddMinutes(40))), "NETT");
        var saved = await site.SavedAsync();
        Assert.Equal(new[] { (At, At.AddMinutes(20)), (At.AddMinutes(20), At.AddMinutes(40)) }, saved.Select(q => (q.StopStart, q.StopEnd)));
    }

    [Fact]
    public async Task Removing_a_cause_changed_since_asks_first_and_undo_never_doubles_one()
    {
        using var site = await Site.OpenAsync();
        await site.Planning().SaveQualificationAsync(Cause(At, At.AddMinutes(20)));
        QualRow Stop() => Row("CC01", At, At.AddMinutes(20));
        var (first, second) = (await site.BoardAsync(Stop()), await site.BoardAsync(Stop()));
        await site.QualifyAsync(Karim, second, "NETT");

        var refused = await Refused(() => site.Service.RemoveAsync(site.Admin, Anne, first, first.All[0]));
        Assert.Equal(("NETT", "Karim"), (refused.Clashes[0].Stored!.CauseCode, refused.Clashes[0].By));
        Assert.Single(await site.SavedAsync());

        // Karim takes it off, Anne gives another: « Annuler » does not add a second one.
        var causes = StopQualificationService.CausesOf(second, second.All[0]);
        await site.Service.RemoveAsync(site.Admin, Karim, second, second.All[0]);
        await site.QualifyAsync(Anne, await site.BoardAsync(Stop()), "ELEC");
        var undo = await Refused(() => site.Service.RestoreAsync(site.Admin, Karim, second, causes));
        Assert.Equal("ELEC", Assert.Single(await site.SavedAsync()).CauseCode);
        Assert.Null(second.All[0].Qualification);
        await site.Service.RestoreAsync(site.Admin, Karim, second, causes, undo.Clashes);
        Assert.Equal("NETT", Assert.Single(await site.SavedAsync()).CauseCode);

        // Taken off by Karim while Anne changes it: said too, and written only if she insists.
        var open = await site.BoardAsync(Stop());
        await site.Service.RemoveAsync(site.Admin, Karim, second, second.All[0]);
        var gone = await Refused(() => site.QualifyAsync(Anne, open, "MECA"));
        Assert.Equal((true, "Karim"), (gone.Clashes[0].Stored == null, gone.Clashes[0].By));
        Assert.Empty(await site.SavedAsync());
        await site.QualifyAsync(Anne, open, "MECA", gone.Clashes);
        Assert.Single(await site.SavedAsync());
    }

    [Fact]
    public async Task Declared_pannes_do_not_double_nor_lose_the_change_of_someone_else()
    {
        using var site = await Site.OpenAsync();
        var machines = await site.Service.MachinesAsync(site.Admin);
        ManualStop Hours(double from, double to) => new("CC01", Day, TimeSpan.FromHours(from), TimeSpan.FromHours(to));
        var declared = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            try
            {
                await site.Service.DeclareAsync(site.Admin, i % 2 == 0 ? Anne : Karim, machines, Hours(8, 9), new QualForm("MECA"));
                return "";
            }
            catch (RuleViolationException ex)
            {
                return ex.Message;
            }
        })));
        Assert.Single(declared, m => m == "");
        Assert.All(declared.Where(m => m != ""), m => Assert.Matches("a déjà un arrêt à ce moment.*donné par (Anne|Karim)", m));

        QualBoard Page(StopQualification q)
        {
            var row = Row("CC01", q.StopStart, q.StopEnd);
            row.Qualification = q;
            return new QualBoard { All = new() { row } };
        }
        var (a, b) = (Page((await site.SavedAsync())[0]), Page((await site.SavedAsync())[0]));
        await site.Service.ChangeDeclaredAsync(site.Admin, Karim, machines, b, b.All[0], Hours(8, 8.5), new QualForm("ELEC"));
        // Anne moves the hours of a panne that Karim just moved.
        await Assert.ThrowsAnyAsync<Exception>(() => site.Service.ChangeDeclaredAsync(site.Admin, Anne, machines, a, a.All[0], Hours(8, 9.5), new QualForm("NETT")));
        var kept = Assert.Single(await site.SavedAsync());
        Assert.Equal(("ELEC", Day.AddHours(8.5)), (kept.CauseCode, kept.StopEnd));

        // Taken off meanwhile: not declared again unseen.
        var c = Page((await site.SavedAsync())[0]);
        await site.Planning(Karim).DeleteQualificationAsync(kept.Id);
        var gone = await Refused(() => site.Service.ChangeDeclaredAsync(site.Admin, Anne, machines, c, c.All[0], Hours(8, 9.5), new QualForm("NETT")));
        Assert.Null(gone.Clashes[0].Stored);
        Assert.Empty(await site.SavedAsync());
        await site.Service.ChangeDeclaredAsync(site.Admin, Anne, machines, c, c.All[0], Hours(8, 9.5), new QualForm("NETT"), gone.Clashes);
        Assert.Single(await site.SavedAsync());
    }

    [Fact]
    public async Task A_chef_cannot_replace_the_cause_of_another_team()
    {
        using var site = await Site.OpenAsync();
        var pc = await site.App.Admin.CreatePlatformAsync(site.Admin, new PlatformChange("Couscous", "", true, new[] { new PlatformMachine("CC01", Spiga.Core.Plant.Sectors.Couscous) }));
        var chef = await site.App.UserAsync(site.Admin, "chef.b", "chef-equipe", DataScope.Of("Equipe B", new[] { pc }));
        var page = await site.BoardAsync(Row("CC01", At, At.AddMinutes(20)));
        var theirs = Cause(At, At.AddMinutes(20));
        theirs.Team = "Equipe A";
        await site.Planning().SaveQualificationAsync(theirs);
        Task<int> Save(IReadOnlyList<QualificationClash>? replace) => site.Service.QualifyAsync(chef, Karim, page, page.All, new QualForm("NETT"), replace);
        var refused = await Refused(() => Save(null));
        Assert.False(await site.Service.MayReplaceAsync(chef, refused.Clashes));
        Assert.True(await site.Service.MayReplaceAsync(site.Admin, refused.Clashes));
        await Assert.ThrowsAsync<AccessDeniedException>(() => Save(refused.Clashes));
        Assert.Equal("MECA", Assert.Single(await site.SavedAsync()).CauseCode);
    }

    [Fact]
    public async Task A_cause_given_since_the_form_was_opened_is_said_after_a_refresh()
    {
        using var site = await Site.OpenAsync();
        QualRow Stop() => Row("CC01", At, At.AddMinutes(20));
        var before = await site.BoardAsync(Stop());
        await site.QualifyAsync(Anne, await site.BoardAsync(Stop()), "MECA");
        var now = await site.BoardAsync(Stop());
        var changed = Assert.Single(await site.Service.ChangedAsync(site.Admin, before, now, before.All));
        Assert.Equal(("MECA", "Anne"), (changed.Stored!.CauseCode, changed.By));
        Assert.Empty(await site.Service.ChangedAsync(site.Admin, now, await site.BoardAsync(Stop()), now.All));
        // Read and shown: saving replaces it without another question.
        await site.QualifyAsync(Karim, now, "NETT");
        Assert.Equal("NETT", Assert.Single(await site.SavedAsync()).CauseCode);
    }

    // ---------- N4: Arrêts says what the other screens say ----------

    [Fact]
    public void A_stop_in_a_planned_slot_is_named_as_on_the_other_screens()
    {
        var slot = new MaintenanceEvent { MachineId = "CC04", Kind = SlotKind.PlannedStop, Task = "Nettoyage planifié", PlannedStart = At, DurationMinutes = 120 };
        var stop = new ProductionStop { MachineId = "CC04", Start = At, End = At.AddHours(1), RunStart = At, IsLive = true, NoDataMinutes = 60, Slot = slot };
        Assert.Equal(("Arrêt planifié", "Nettoyage planifié", CauseFamily.Planifie, false), (stop.TypeLabel, stop.CauseLabel, stop.CauseFamily, stop.NeedsCause));
        // A cause somebody gave is shown before the slot.
        stop.Qualification = Cause(At, At.AddHours(1));
        Assert.Equal((StopCauses.Label("MECA"), CauseFamily.Panne), (stop.CauseLabel, stop.CauseFamily));
    }

    // N5
    [Fact]
    public async Task Statistiques_says_that_the_production_database_is_down()
    {
        using var site = await Site.OpenAsync(); // no production table to read the run hours from
        var settings = new AppSettings();
        var service = new StopStatsService(site.Live.Factory, site.App.Options, settings, new TeamScheduleService(settings), site.App.Clock);
        var filter = new StatsFilter(7, null, null, false);
        var stats = await service.LoadAsync(site.Admin, filter);
        Assert.Null(stats.ProductionError);
        await service.AddRunHoursAsync(site.Admin, filter, stats);
        Assert.StartsWith("Base de production injoignable : ", stats.ProductionError);
    }
}
