using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// Causes of the stops: what opening the page may write, who may write what,
// and one definition of period, duration, MTBF and MTTR (audit of December
// 2026: SH-03, SH-07, M3, M4, M9 to M11, M14, M17, M19).
public class StopRulesTests
{
    private static readonly DateTime Day = new(2026, 11, 17);
    private static readonly ChangeAuthor Author = new("maint", "Maintenance", "PC-TEST");

    private static StopQualification Cause(string machine, DateTime start, DateTime end, string cause = "MECA", string team = "Equipe B", string? component = null, bool manual = false)
    {
        var (date, shift, _) = Postes.Of(start);
        return new() { MachineId = machine, StopStart = start, StopEnd = end, ShiftDate = date, ShiftId = shift, Team = team, CauseCode = cause, Component = component, IsManual = manual };
    }

    private static ProductionStop Stop(string machine, DateTime start, DateTime end) => new() { MachineId = machine, Start = start, End = end, RunStart = start };

    private static QualRow Row(string machine, DateTime start, DateTime end, DateTime? run = null, bool live = false, StopQualification? q = null, string team = "Equipe B")
    {
        var (date, shift, _) = Postes.Of(start);
        return new() { MachineId = machine, MachineName = machine, Start = start, End = end, RunStart = run ?? start, ShiftDate = date, ShiftId = shift,
            Team = team, Minutes = (end - start).TotalMinutes, IsLive = live, Qualification = q };
    }

    private static string Text(IEnumerable<StopQualification> causes)
        => string.Join("\n", causes.OrderBy(q => q.Id).Select(q => $"{q.Id} {q.MachineId} {q.StopStart:s} {q.StopEnd:s} {q.CauseCode} {q.Team} {q.ExpectedEnd:s}"));

    // ---------- SH-03: opening the page ----------

    [Fact]
    public void A_stop_takes_the_nearest_cause()
    {
        // The end of a night and the start of the next poste: both within 3 min of 06:00.
        var night = Cause("CC01", Day.AddHours(5).AddMinutes(58), Day.AddHours(6), "NETT");
        var morning = Cause("CC01", Day.AddHours(6), Day.AddHours(6).AddMinutes(5));
        (night.Id, morning.Id) = (1, 2);
        var stop = Stop("CC01", Day.AddHours(6), Day.AddHours(6).AddMinutes(5));

        Assert.Same(morning, StopMatching.Nearest(new[] { stop }, new[] { night, morning })[stop]);
        // Each cause once, the closest pair first, whatever the order.
        var before = Stop("CC01", Day.AddHours(5).AddMinutes(57), Day.AddHours(6));
        var both = StopMatching.Nearest(new[] { stop, before }, new[] { night, morning });
        Assert.Equal((night, morning), (both[before], both[stop]));
        Assert.Empty(StopMatching.Nearest(new[] { Stop("PC01", Day.AddHours(6), Day.AddHours(7)) }, new[] { night, morning }));
    }

    [Fact]
    public async Task Opening_the_page_leaves_the_causes_of_finished_stops_alone()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var planning = new PlanningRepository(app.AppData, live.Factory) { Author = Author };
        var short1 = Cause("CC01", Day.AddHours(20).AddMinutes(5), Day.AddHours(20).AddMinutes(35));
        var next = Cause("CC01", Day.AddHours(20).AddMinutes(35), Day.AddHours(20).AddMinutes(50), "NETT");
        await planning.SaveQualificationAsync(short1);
        await planning.SaveQualificationAsync(next);
        var before = await planning.GetQualificationsAsync(Day, Day.AddDays(1));

        // The counter now says it ended 5 min later; and a stop nobody qualified, over a saved cause.
        var saved = await planning.GetQualificationsAsync(Day, Day.AddDays(1));
        var rows = new List<QualRow>
        {
            Row("CC01", short1.StopStart, short1.StopEnd.AddMinutes(5), q: saved[0]),
            Row("CC01", Day.AddHours(20).AddMinutes(40), Day.AddHours(21), run: short1.StopStart),
        };
        await StopQualificationService.GiveAutomaticCausesAsync(planning, rows, saved, Day, Day.AddDays(1), Day.AddHours(14).AddMinutes(20));

        Assert.Equal(Text(before), Text(await planning.GetQualificationsAsync(Day, Day.AddDays(1))));
        Assert.Null(rows[1].Qualification);
    }

    [Fact]
    public async Task A_stop_still_running_is_followed_up_to_the_next_cause()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var planning = new PlanningRepository(app.AppData, live.Factory) { Author = Author };
        var start = Day.AddHours(13).AddMinutes(30);
        await planning.SaveQualificationAsync(Cause("CC01", start, Day.AddHours(13).AddMinutes(50), component: "Capteur"));
        await planning.SaveQualificationAsync(Cause("PC01", start, Day.AddHours(13).AddMinutes(40)));
        await planning.SaveQualificationAsync(Cause("PC01", Day.AddHours(13).AddMinutes(50), Day.AddHours(13).AddMinutes(55), "NETT", manual: true));
        var saved = await planning.GetQualificationsAsync(Day, Day.AddDays(1));
        var rows = new List<QualRow>
        {
            Row("CC01", start, Day.AddHours(14), live: false, q: saved.Single(q => q.MachineId == "CC01")),
            Row("CC01", Day.AddHours(14), Day.AddHours(14).AddMinutes(20), run: start, live: true, team: "Equipe A"),
            Row("PC01", start, Day.AddHours(13).AddMinutes(58), live: true, q: saved.First(q => q.MachineId == "PC01")),
        };
        await StopQualificationService.GiveAutomaticCausesAsync(planning, rows, saved, Day, Day.AddDays(1), Day.AddHours(14).AddMinutes(20));

        var after = await planning.GetQualificationsAsync(Day, Day.AddDays(1));
        var cc = after.Where(q => q.MachineId == "CC01").ToList();
        Assert.Equal(new[] { (start, Day.AddHours(14), "Equipe B"), (Day.AddHours(14), Day.AddHours(14).AddMinutes(20), "Equipe A") },
            cc.Select(q => (q.StopStart, q.StopEnd, q.Team)));
        Assert.Equal(("MECA", "Capteur"), (cc[1].CauseCode, cc[1].Component));
        // Never over the panne declared after it.
        Assert.Equal(Day.AddHours(13).AddMinutes(50), after.First(q => q.MachineId == "PC01").StopEnd);
        // M17: not in the name of whoever opened the page.
        Assert.DoesNotContain(await app.AuditAsync(), e => e.UserLogin == "maint" && e.Action.EndsWith("modification"));
        Assert.Contains(await app.AuditAsync(), e => e.UserLogin == "automatique");
        // Opened again: nothing more.
        var text = Text(after);
        await StopQualificationService.GiveAutomaticCausesAsync(planning, rows, saved, Day, Day.AddDays(1), Day.AddHours(14).AddMinutes(20));
        Assert.Equal(text, Text(await planning.GetQualificationsAsync(Day, Day.AddDays(1))));
    }

    // Qualified during the stop, and nobody opened the page before its end.
    [Fact]
    public async Task A_cause_given_during_a_stop_goes_to_its_end_even_seen_later()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var planning = new PlanningRepository(app.AppData, live.Factory) { Author = Author };
        var (start, given, end) = (Day.AddHours(8).AddMinutes(35), Day.AddHours(9).AddMinutes(13), Day.AddHours(9).AddMinutes(38));
        async Task GiveAsync(string machine, DateTime at)
        {
            await planning.SaveQualificationAsync(Cause(machine, start, given));
            using var c = await app.Db.OpenAsync();
            await Dapper.SqlMapper.ExecuteAsync(c, "UPDATE PlanStopQualifications SET CreatedAt = @at WHERE MachineId = @machine", new { at, machine });
        }
        await GiveAsync("PL02", given);
        await GiveAsync("PL03", given.AddMinutes(1));
        // From a list read 20 min before: the stop was still going on.
        await GiveAsync("PC01", given.AddMinutes(20));
        // Given once the stop was over: its end is not touched.
        await GiveAsync("CC01", end.AddHours(2));
        // Another cause before the end: never over it.
        await planning.SaveQualificationAsync(Cause("PL03", end.AddMinutes(-10), end, "NETT", manual: true));

        var saved = await planning.GetQualificationsAsync(Day, Day.AddDays(1));
        var stops = new[] { "PL02", "PL03", "CC01", "PC01" }.Select(m => Stop(m, start, end)).ToList();
        Assert.Equal(3, await StopQualificationService.FollowStopsAsync(planning, stops, StopMatching.Nearest(stops, saved), saved));

        var after = await planning.GetQualificationsAsync(Day, Day.AddDays(1));
        DateTime EndOf(string machine) => after.Single(q => q.MachineId == machine && !q.IsManual).StopEnd;
        Assert.Equal((end, end.AddMinutes(-10), given, end), (EndOf("PL02"), EndOf("PL03"), EndOf("CC01"), EndOf("PC01")));
        Assert.Contains(await app.AuditAsync(), e => e.UserLogin == "automatique");
        // Seen again: nothing more.
        Assert.Equal(0, await StopQualificationService.FollowStopsAsync(planning, stops, StopMatching.Nearest(stops, after), after));
    }

    // The machine writes nothing any more: « now » is not the end of its stop.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_silence_is_never_saved_as_the_end_of_a_stop(bool stillStopped)
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var planning = new PlanningRepository(app.AppData, live.Factory) { Author = Author };
        var settings = new AppSettings { PlannedBreaks = new() };
        var (start, silent, back) = (Day.AddHours(8).AddMinutes(34), Day.AddHours(8).AddMinutes(54), Day.AddHours(15));
        await planning.SaveQualificationAsync(Cause("CC01", start, Day.AddHours(8).AddMinutes(50)));
        using (var c = await app.Db.OpenAsync())
            await Dapper.SqlMapper.ExecuteAsync(c, "UPDATE PlanStopQualifications SET CreatedAt = @at", new { at = Day.AddHours(8).AddMinutes(50) });

        LineSegment Part(LineState state, DateTime from, DateTime to) => new() { MachineId = "CC01", State = state, StartTime = from, EndTime = to };
        async Task<int> SeenAsync(DateTime now, params LineSegment[] segments)
        {
            var stops = StopDetector.Detect(segments, Day.AddHours(6), now, settings, new TeamScheduleService(settings), new Dictionary<string, string>());
            var saved = await planning.GetQualificationsAsync(Day, Day.AddDays(1));
            return await StopQualificationService.FollowStopsAsync(planning, stops, StopMatching.Nearest(stops, saved), saved);
        }
        async Task<List<(DateTime, DateTime)>> SavedAsync()
            => (await planning.GetQualificationsAsync(Day, Day.AddDays(1))).OrderBy(q => q.StopStart).Select(q => (q.StopStart, q.StopEnd)).ToList();
        var stopped = Part(LineState.Stopped, start, silent);

        // Silent into the next poste: what was read, and nothing for that poste.
        Assert.Equal(1, await SeenAsync(back, stopped, Part(LineState.NoData, silent, back)));
        Assert.Equal(new[] { (start, silent) }, await SavedAsync());

        // It writes again: it was stopped all along, or had been producing.
        var after = Part(LineState.Producing, back, back.AddHours(1));
        if (stillStopped)
        {
            Assert.Equal(2, await SeenAsync(back.AddHours(1), stopped, Part(LineState.NoData, silent, back), after));
            Assert.Equal(new[] { (start, Day.AddHours(14)), (Day.AddHours(14), back) }, await SavedAsync());
        }
        else
        {
            Assert.Equal(0, await SeenAsync(back.AddHours(1), stopped, Part(LineState.Unplaced, silent, back), after));
            Assert.Equal(new[] { (start, silent) }, await SavedAsync());
        }
    }

    // ---------- R1: a stop still running in a planned slot ----------

    private static MaintenanceEvent Slot(DateTime start, DateTime end, SlotKind kind = SlotKind.PlannedStop, string task = "Nettoyage planifié")
        => new() { MachineId = "CC04", Kind = kind, Task = task, PlannedStart = start, DurationMinutes = (int)(end - start).TotalMinutes };

    [Fact]
    public void The_slot_of_a_stop_follows_the_other_screens_while_it_runs()
    {
        var (start, now) = (Day.AddHours(14), Day.AddHours(15));
        MaintenanceEvent? Of(bool live, DateTime at, params MaintenanceEvent[] slots) => StopRules.SlotOf("CC04", start, at, live, slots, at, Array.Empty<CalendarRefusal>());

        var cleaning = Slot(start.AddMinutes(30), Day.AddHours(16));
        // In the slot right now, even if the stop began before it (OngoingStopService says so too).
        Assert.Same(cleaning, Of(true, now, cleaning));
        Assert.Null(StopRules.SlotOf("CC01", start, now, true, new[] { cleaning }, now, Array.Empty<CalendarRefusal>()));
        // Not begun, or over with the line still stopped: a cause is needed.
        Assert.Null(Of(true, now, Slot(Day.AddHours(15.5), Day.AddHours(16))));
        Assert.Null(Of(true, now, Slot(start, now)));
        // A planned stop before a maintenance.
        Assert.Same(cleaning, Of(true, now, Slot(start, Day.AddHours(16), SlotKind.Maintenance), cleaning));
        // Finished: 80 % of it.
        Assert.Null(Of(false, now, cleaning));
        Assert.NotNull(Of(false, now, Slot(start.AddMinutes(12), now)));
    }

    [Fact]
    public async Task A_stop_running_in_a_planned_slot_is_explained_and_nothing_is_saved_before_its_end()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var planning = new PlanningRepository(app.AppData, live.Factory) { Author = Author };
        await planning.SaveEventAsync(Slot(Day.AddHours(13), Day.AddHours(16)));
        var now = Day.AddHours(15);
        // Over two postes: the first piece is over, the stop is not.
        List<QualRow> Rows(bool running) => new()
        {
            Row("CC04", Day.AddHours(13), Day.AddHours(14)),
            Row("CC04", Day.AddHours(14), now, run: Day.AddHours(13), live: running, team: "Equipe A"),
        };
        Task<List<StopQualification>> Saved() => planning.GetQualificationsAsync(Day, Day.AddDays(1));

        var rows = Rows(true);
        Assert.Equal(0, await StopQualificationService.GiveAutomaticCausesAsync(planning, rows, await Saved(), Day, now, now));
        Assert.Empty(await Saved());
        var board = new QualBoard { All = rows };
        Assert.Equal((0, 0d, 100d), (board.View(null, true).OpenCount, board.View(null, true).OpenMinutes, board.View(null, true).Rate));
        Assert.Empty(board.View(null, true).Rows);
        Assert.All(board.View(null, false).Rows, r => Assert.Equal("Arrêt planifié · Nettoyage planifié", r.CauseLabel));

        // Ended: saved, once per poste.
        rows = Rows(false);
        Assert.Equal(2, await StopQualificationService.GiveAutomaticCausesAsync(planning, rows, await Saved(), Day, now, now));
        Assert.All(await Saved(), q => Assert.Equal("NOPLAN", q.CauseCode));

        // The slot over and the line still stopped: « sans cause » again, as on the other screens.
        now = Day.AddHours(17);
        rows = new() { Row("CC04", Day.AddHours(16.5), now, live: true) };
        await StopQualificationService.GiveAutomaticCausesAsync(planning, rows, new(), Day, now, now);
        Assert.Equal(1, new QualBoard { All = rows }.View(null, true).OpenCount);
    }

    // ---------- R3: the stop of a link ----------

    [Fact]
    public void A_stop_that_is_not_in_the_list_is_never_replaced_by_another()
    {
        var at = Day.AddHours(17);
        var (mine, other) = (Row("CC01", at, at.AddMinutes(20)), Row("CC01", Day.AddHours(11), Day.AddHours(12)));
        var rows = new[] { other, mine };
        Assert.Same(mine, QualBoard.Find(rows, "CC01", at));
        // Its start read again, a reading later.
        Assert.Same(mine, QualBoard.Find(rows, "CC01", at.AddMinutes(-1)));
        Assert.Null(QualBoard.Find(rows, "CC01", at.AddMinutes(10)));
        Assert.Null(QualBoard.Find(rows, "CC02", at));
        Assert.Null(QualBoard.Find(rows, "", default));
        // The poste before: another team's stop, however close.
        Assert.Null(QualBoard.Find(new[] { Row("CC01", Day.AddHours(14), Day.AddHours(15)) }, "CC01", Day.AddHours(13).AddMinutes(58)));
    }

    // ---------- the own team only ----------

    private static StopQualificationService Service(TestApp app, LiveDb live, AppSettings settings)
        => new(live.Factory, app.Options, settings, new TeamScheduleService(settings), app.Clock);

    [Fact]
    public async Task A_chef_qualifies_the_stops_of_the_own_team_only()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var pc = await app.Admin.CreatePlatformAsync(admin, new PlatformChange("Pâte courte", "", true, new[] { new PlatformMachine("PC01", Sectors.PateCourte) }));
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", DataScope.Of("Equipe B", new[] { pc }));
        var service = Service(app, live, new AppSettings());
        var start = Day.AddHours(13).AddMinutes(30);
        var mine = Row("PC01", start, Day.AddHours(14));
        var rest = Row("PC01", Day.AddHours(14), Day.AddHours(14).AddMinutes(40), run: start, team: "Equipe A");
        var elsewhere = Row("CC01", Day.AddHours(9), Day.AddHours(10));
        var board = new QualBoard { All = new() { mine, rest, elsewhere }, Sees = t => StopRules.Sees(chef, StopQualificationService.Permission, t) };

        // The long stop: his part only.
        Assert.Equal(1, await service.QualifyAsync(chef, Author, board, new[] { mine }, new QualForm("MECA")));
        Assert.Null(rest.Qualification);
        // Another team's poste, another line: refused, nothing written.
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.QualifyAsync(chef, Author, board, new[] { rest }, new QualForm("MECA")));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.QualifyAsync(chef, Author, board, new[] { mine, elsewhere }, new QualForm("NETT")));
        Assert.Equal("MECA", mine.Qualification!.CauseCode);
        // Nor removed, nor read.
        await service.QualifyAsync(admin, Author, board, new[] { rest }, new QualForm("ELEC"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.RemoveAsync(chef, Author, board, rest));
        Assert.NotNull(rest.Qualification);
        Assert.DoesNotContain(rest, board.View(null, false).Rows);
        // His own: off, and back with « Annuler ».
        var causes = StopQualificationService.CausesOf(board, mine).Where(c => c.Row == mine).ToList();
        Assert.Equal(1, await service.RemoveAsync(chef, Author, board, mine));
        Assert.NotNull(rest.Qualification);
        await service.RestoreAsync(chef, Author, board, causes);
        Assert.Equal(causes[0].Cause, mine.Qualification);

        // Without the right: nothing at all, the planning included.
        var reader = await app.UserAsync(admin, "lecteur", "direction");
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.QualifyAsync(reader, Author, board, new[] { mine }, new QualForm("MECA")));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.LoadAsync(reader, Author, new QualFilter()));
        var planning = new PlanningBoardService(live.Factory, app.Options, new AppSettings(), app.Clock);
        await Assert.ThrowsAsync<AccessDeniedException>(() => planning.SaveEventAsync(chef, Author, new List<Machine> { new() { MachineId = "PC01" } },
            new EventForm(SlotKind.Maintenance, "PC01", "Graissage", Day, "14:00", Day, "15:00"), null, null));
    }

    // ---------- pannes declared by hand ----------

    [Fact]
    public async Task Wrong_times_and_overlaps_are_refused()
    {
        using var app = new TestApp(); // 17/11 10:00
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var service = Service(app, live, new AppSettings());
        var machines = await service.MachinesAsync(admin);
        Task Declare(double from, double to, bool nextDay = false, QualBoard? board = null, DateTime? day = null)
            => service.DeclareAsync(admin, Author, machines, new ManualStop("CC01", day ?? Day, TimeSpan.FromHours(from), TimeSpan.FromHours(to), nextDay), new QualForm("MECA"), board);

        foreach (var (from, to, next) in new[] { (9.0, 8.0, false), (8.0, 8.0, false), (9.0, 11.0, false), (9.0, 8.0, true), (11.0, 12.0, false) })
            await Assert.ThrowsAsync<RuleViolationException>(() => Declare(from, to, next));
        await Declare(8, 9);
        await Assert.ThrowsAsync<RuleViolationException>(() => Declare(8, 9));
        await Assert.ThrowsAsync<RuleViolationException>(() => Declare(8.5, 9.5));
        await Declare(9, 9.5);
        // The counter saw it: it is in the list.
        var seen = new QualBoard { All = new() { Row("CC01", Day.AddHours(6), Day.AddHours(7)) } };
        await Assert.ThrowsAsync<RuleViolationException>(() => Declare(6.5, 7.5, board: seen));
        Assert.Equal(2, (await new PlanningRepository(app.AppData, live.Factory).GetQualificationsAsync(Day.AddDays(-3), Day.AddDays(2))).Count);
    }

    [Fact]
    public async Task A_declared_panne_is_cut_by_poste_and_its_hours_can_change()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var service = Service(app, live, new AppSettings { PlannedBreaks = new() { new PlannedBreak { Start = new TimeSpan(20, 0, 0), DurationMinutes = 20 } } });
        var machines = await service.MachinesAsync(admin);
        var yesterday = Day.AddDays(-1);
        var board = new QualBoard();
        var pieces = await service.DeclareAsync(admin, Author, machines,
            new ManualStop("CC01", yesterday, TimeSpan.FromHours(20), TimeSpan.FromHours(0.5), NextDay: true), new QualForm("MECA"), board);
        Assert.Equal(new[] { (2, yesterday.AddHours(22)), (3, Day.AddHours(0.5)) }, pieces.Select(q => (q.ShiftId, q.StopEnd)));
        var row = service.Add(board, pieces, "CC01");
        // One panne of two postes, without the break.
        Assert.Equal(100, row.Minutes);
        Assert.Equal(2, StopQualificationService.CausesOf(board, row).Count);

        var changed = await service.ChangeDeclaredAsync(admin, Author, machines, board, row,
            new ManualStop("CC01", yesterday, TimeSpan.FromHours(20.5), TimeSpan.FromHours(21)), new QualForm("ELEC"));
        service.Add(board, changed, "CC01");
        var saved = Assert.Single(await new PlanningRepository(app.AppData, live.Factory).GetQualificationsAsync(yesterday, Day.AddDays(1)));
        Assert.Equal((yesterday.AddHours(20.5), yesterday.AddHours(21), "ELEC", true), (saved.StopStart, saved.StopEnd, saved.CauseCode, saved.IsManual));
        Assert.Single(board.All);
    }

    [Fact]
    public async Task The_expected_return_comes_after_the_stop()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var service = Service(app, live, new AppSettings());
        var row = Row("CC01", Day.AddHours(8), Day.AddHours(9));
        var board = new QualBoard { All = new() { row } };
        await Assert.ThrowsAsync<RuleViolationException>(() => service.QualifyAsync(admin, Author, board, new[] { row }, new QualForm("MECA", ExpectedDate: Day.AddDays(-10))));
        await Assert.ThrowsAsync<RuleViolationException>(() => service.QualifyAsync(admin, Author, board, new[] { row }, new QualForm("MECA", ExpectedTime: "07:00")));
        // A time alone: today.
        await service.QualifyAsync(admin, Author, board, new[] { row }, new QualForm("MECA", ExpectedTime: "14:30:00"));
        Assert.Equal(Day.AddHours(14.5), row.Qualification!.ExpectedEnd);
    }

    // ---------- one definition for the three screens ----------

    [Theory]
    [InlineData(1, "2026-11-17T10:00", "2026-11-17T06:00")]
    [InlineData(1, "2026-11-17T00:55", "2026-11-16T06:00")]
    [InlineData(7, "2026-11-17T10:00", "2026-11-11T06:00")]
    [InlineData(7, "2026-11-17T01:01", "2026-11-10T06:00")]
    public void Seven_days_start_at_the_same_moment_on_the_three_screens(int days, string at, string from)
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var now = DateTime.Parse(at);
        app.Clock.Now = now;
        var settings = new AppSettings();
        var teams = new TeamScheduleService(settings);
        var start = DateTime.Parse(from);
        Assert.Equal(start, new StopStatsService(live.Factory, app.Options, settings, teams, app.Clock).Range(days).From);
        Assert.Equal(start, Service(app, live, settings).Range(days).From);
        var today = new StopListService(live.Factory, app.Options, settings, teams, app.Clock).Today;
        Assert.Equal(start, StopMatching.PostesOf(today.AddDays(1 - days), today).From);
    }

    [Fact]
    public async Task Stops_last_the_same_on_the_three_screens_and_only_pannes_make_the_mttr()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var settings = new AppSettings { PlannedBreaks = new() { new PlannedBreak { Start = new TimeSpan(8, 0, 0), DurationMinutes = 20 } } };
        var teams = new TeamScheduleService(settings);
        var planning = new PlanningRepository(app.AppData, live.Factory);
        // 23 min over the break: 13 min net; a panne over two postes; a setting; a cleaning with no component.
        await planning.SaveQualificationAsync(Cause("CC01", Day.AddHours(8).AddMinutes(10), Day.AddHours(8).AddMinutes(33), component: "Capteur"));
        var yesterday = Day.AddDays(-1);
        await planning.SaveQualificationAsync(Cause("PC01", yesterday.AddHours(13).AddMinutes(30), yesterday.AddHours(14), "ELEC", component: "Moteur"));
        await planning.SaveQualificationAsync(Cause("PC01", yesterday.AddHours(14), yesterday.AddHours(14).AddMinutes(17), "ELEC", component: "Moteur"));
        await planning.SaveQualificationAsync(Cause("PC01", yesterday.AddHours(16), yesterday.AddHours(18), "FORMAT"));

        var stats = await new StopStatsService(live.Factory, app.Options, settings, teams, app.Clock).LoadAsync(admin, new StatsFilter(7, null, null, false));
        var list = await new StopListService(live.Factory, app.Options, settings, teams, app.Clock).SearchAsync(admin, new StopsFilter(Day.AddDays(-6), Day));
        var board = await Service(app, live, settings).LoadAsync(admin, Author, new QualFilter(7));
        Assert.Equal(180, stats.Minutes);
        Assert.Equal(180, list.NetMinutes);
        Assert.Equal(180, board.View(null, false).Rows.Sum(r => r.Minutes));
        // Two pannes, 13 min and 47 min: 30 min each; the 2 h of change of format are not repairs.
        Assert.Equal(2, stats.Failures);
        Assert.Equal("30 min", stats.Tiles[3].Value);
        // The components among the stops that have one: up to 100 %.
        Assert.Equal(new[] { "Moteur", "Capteur" }, stats.ByComponent.Select(g => g.Label));
        Assert.Equal(100, stats.ByComponent[^1].Cumul!.Value, 3);
        Assert.StartsWith("Moteur, Capteur représentent 100 %", stats.ParetoCaption);
    }

    // A list opened before Paramètres renamed the team: neither refused to
    // the team, nor written back under the former name.
    [Fact]
    public async Task A_cause_given_from_a_list_read_before_a_rename_takes_the_new_name()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var settings = new AppSettings();
        var service = Service(app, live, settings);
        var poste = Day.AddHours(9);
        var old = new TeamScheduleService(settings).GetTeamForShift(Day, 1);
        var row = new QualRow { MachineId = "CC01", Start = poste, End = poste.AddHours(1), RunStart = poste, ShiftDate = Day, ShiftId = 1, Team = old };
        var board = new QualBoard { All = new() { row } };
        settings.TeamRotation.TeamNames = settings.TeamRotation.TeamNames.Select(n => n == old ? "Equipe Alpha" : n).ToArray();
        var chef = await app.UserAsync(admin, "chef.alpha", "chef-equipe", DataScope.Of("Equipe Alpha", Array.Empty<Platform>()));
        Assert.Equal(1, await service.QualifyAsync(chef, Author, board, new[] { row }, new QualForm("MECA")));
        Assert.Equal("Equipe Alpha", Assert.Single(await new PlanningRepository(app.AppData, live.Factory).GetQualificationsAsync(Day, Day.AddDays(1))).Team);
    }

    // A bar of the Pareto opens on Arrêts the stops it counted.
    [Fact]
    public void A_bar_of_the_pareto_keeps_its_own_stops()
    {
        ProductionStop Stop(string? cause, string? component = null) => new()
        {
            MachineId = "CC01", Team = "Equipe B", Qualification = cause == null ? null : new StopQualification { CauseCode = cause, Component = component },
        };
        var all = new List<ProductionStop> { Stop("MECA", "Capteur"), Stop("ELEC", " capteur"), Stop("NETT", "Capteur"), Stop("MECA"), Stop(null) };
        var any = new StopsFilter(Day, Day);
        int Left(StopsFilter f) => all.Count(f.About);
        Assert.False(any.IsAbout);
        Assert.Equal(5, Left(any));
        Assert.Equal(2, Left(any with { Cause = "Panne mécanique" }));
        Assert.Equal(3, Left(any with { Component = "Capteur" }));
        Assert.Equal(2, Left(any with { Component = "Capteur", PannesOnly = true }));
        Assert.Equal("composant « Capteur », pannes seulement", (any with { Component = "Capteur", PannesOnly = true }).AboutText);
    }
}
