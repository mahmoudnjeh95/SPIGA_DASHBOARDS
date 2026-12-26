using Dapper;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// The cause a slot of the Planification gives to a stop, taken off by a
// person: it stays off, on every screen, and another slot is not concerned.
public class CalendarRefusalTests
{
    private static readonly DateTime Day = new(2026, 11, 17);
    private static readonly ChangeAuthor Anne = new("anne", "Anne", "PC-A");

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

        public PlanningRepository Planning => new(App.AppData, Live.Factory) { Author = Anne };

        public async Task<MaintenanceEvent> SlotAsync(string task, DateTime start, int minutes, SlotKind kind = SlotKind.PlannedStop, string machine = "CC01")
        {
            var slot = new MaintenanceEvent { MachineId = machine, Task = task, PlannedStart = start, DurationMinutes = minutes, Kind = kind };
            await Planning.SaveEventAsync(slot);
            return slot;
        }

        // The page opened again: the stops read from the counter, their saved
        // causes, then what the opening gives by itself.
        public async Task<QualBoard> OpenPageAsync(params QualRow[] stops)
        {
            var (from, to) = (Day.AddDays(-1), Day.AddDays(1));
            var saved = await Planning.GetQualificationsAsync(from, to);
            foreach (var r in stops)
            {
                r.Slot = null;
                r.Qualification = saved.FirstOrDefault(q => q.MachineId == r.MachineId && Math.Abs((q.StopStart - r.Start).TotalMinutes) <= StopMatching.ToleranceMinutes);
            }
            await StopQualificationService.GiveAutomaticCausesAsync(Planning, stops.ToList(), saved, from, to, App.Clock.Now);
            return new QualBoard { All = stops.ToList() };
        }

        // What Arrêts and Statistiques say of a stop without a saved cause.
        public async Task<MaintenanceEvent?> ElsewhereAsync(QualRow r)
            => StopRules.SlotOf(r.MachineId, r.Start, r.End, r.IsLive, await Planning.GetEventsAsync(Day.AddDays(-1), Day.AddDays(1)), App.Clock.Now,
                await Planning.GetRefusalsAsync(Day.AddDays(-1), Day.AddDays(1)));

        public void Dispose()
        {
            App.Dispose();
            Live.Dispose();
        }
    }

    private static QualRow Row(DateTime start, DateTime end, DateTime? run = null, string team = "Equipe B", bool live = false)
    {
        var (date, shift, _) = Postes.Of(start);
        return new() { MachineId = "CC01", MachineName = "CC01", Start = start, End = end, RunStart = run ?? start, ShiftDate = date, ShiftId = shift,
            Team = team, Minutes = (end - start).TotalMinutes, IsLive = live };
    }

    [Fact]
    public async Task A_cause_of_the_calendar_taken_off_stays_off()
    {
        using var site = await Site.OpenAsync();
        var slot = await site.SlotAsync("Pas de commande", Day.AddHours(7), 120);
        var stop = Row(Day.AddHours(7), Day.AddHours(8));
        var board = await site.OpenPageAsync(stop);
        Assert.True(stop.IsAuto);

        await site.Service.RemoveAsync(site.Admin, Anne, board, stop);
        // Opened again and again, its start read a minute apart.
        foreach (var shift in new[] { 0, 1, -1 })
        {
            var again = Row(stop.Start.AddMinutes(shift), stop.End);
            await site.OpenPageAsync(again);
            Assert.True(again.NeedsCause);
            Assert.Null(await site.ElsewhereAsync(again));
        }
        // The same slot changed: still the one that was refused.
        slot.Task = "Jour férié";
        slot.DurationMinutes = 180;
        await site.Planning.SaveEventAsync(slot);
        await site.OpenPageAsync(stop);
        Assert.True(stop.NeedsCause);
        // Other stops in the slot are not concerned, even right beside.
        var beside = Row(Day.AddHours(8).AddMinutes(1), Day.AddHours(8).AddMinutes(40));
        await site.OpenPageAsync(stop, beside);
        Assert.True(stop.NeedsCause);
        Assert.Equal("Auto (calendrier) : Jour férié", beside.Qualification?.Comment);
    }

    [Fact]
    public async Task A_different_slot_planned_afterwards_applies()
    {
        using var site = await Site.OpenAsync();
        var first = await site.SlotAsync("Pas de commande", Day.AddHours(7), 120);
        var stop = Row(Day.AddHours(7), Day.AddHours(8));
        await site.Service.RemoveAsync(site.Admin, Anne, await site.OpenPageAsync(stop), stop);

        var other = await site.SlotAsync("Graissage", Day.AddHours(7), 60, SlotKind.Maintenance);
        Assert.Equal(other.Id, (await site.ElsewhereAsync(stop))?.Id);
        var board = await site.OpenPageAsync(stop);
        Assert.Equal(("PREV", "Auto (calendrier) : Graissage"), (stop.Qualification!.CauseCode, stop.Qualification.Comment));
        // Refused too: neither of them comes back.
        await site.Service.RemoveAsync(site.Admin, Anne, board, stop);
        await site.OpenPageAsync(stop);
        Assert.True(stop.NeedsCause);
        Assert.NotEqual(first.Id, other.Id);
    }

    // Two slots over the same stop when it is taken off: the second does not
    // bring back at once what the person has just removed.
    [Fact]
    public async Task Every_slot_over_the_stop_is_refused_with_it()
    {
        using var site = await Site.OpenAsync();
        await site.SlotAsync("Pas de commande", Day.AddHours(7), 120);
        await site.SlotAsync("Graissage", Day.AddHours(7), 60, SlotKind.Maintenance);
        var stop = Row(Day.AddHours(7), Day.AddHours(8));
        await site.Service.RemoveAsync(site.Admin, Anne, await site.OpenPageAsync(stop), stop);
        await site.OpenPageAsync(stop);
        Assert.True(stop.NeedsCause);
    }

    [Fact]
    public async Task The_stop_is_qualified_again_by_hand_and_undo_gives_the_cause_back()
    {
        using var site = await Site.OpenAsync();
        await site.SlotAsync("Pas de commande", Day.AddHours(7), 120);
        var stop = Row(Day.AddHours(7), Day.AddHours(8));
        var board = await site.OpenPageAsync(stop);
        var before = StopQualificationService.CausesOf(board, stop);
        await site.Service.RemoveAsync(site.Admin, Anne, board, stop);
        await site.Service.RestoreAsync(site.Admin, Anne, board, before);
        board = await site.OpenPageAsync(stop);
        Assert.True(stop.IsAuto);

        await site.Service.RemoveAsync(site.Admin, Anne, board, stop);
        await site.Service.QualifyAsync(site.Admin, Anne, board, new[] { stop }, new QualForm("MECA"));
        board = await site.OpenPageAsync(stop);
        Assert.Equal("MECA", stop.Qualification!.CauseCode);
        await site.Service.RemoveAsync(site.Admin, Anne, board, stop);
        await site.OpenPageAsync(stop);
        Assert.True(stop.NeedsCause);
    }

    // A long stop over two postes and two teams: the chef of the first takes
    // the cause off the own part only.
    [Fact]
    public async Task Each_poste_of_a_long_stop_keeps_its_own_answer()
    {
        using var site = await Site.OpenAsync();
        await site.SlotAsync("Pas de commande", Day.AddDays(-1).AddHours(12), 300);
        var start = Day.AddDays(-1).AddHours(13);
        var first = Row(start, Day.AddDays(-1).AddHours(14));
        var second = Row(Day.AddDays(-1).AddHours(14), Day.AddDays(-1).AddHours(16), start, "Equipe A");
        var board = await site.OpenPageAsync(first, second);
        Assert.True(first.IsAuto && second.IsAuto);

        var chef = await site.App.UserAsync(site.Admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        await site.Service.RemoveAsync(chef, Anne, board, first);
        await site.OpenPageAsync(first, second);
        Assert.True(first.NeedsCause);
        Assert.True(second.IsAuto);

        await site.Service.RemoveAsync(site.Admin, Anne, await site.OpenPageAsync(first, second), second);
        await site.OpenPageAsync(first, second);
        Assert.True(first.NeedsCause && second.NeedsCause);
    }

    // The line still stopped: every screen says « Arrêt planifié » (the slot
    // is there), and the refusal counts once the stop is over.
    [Fact]
    public async Task While_the_line_is_stopped_the_slot_is_said_as_on_the_live_screens()
    {
        using var site = await Site.OpenAsync();
        await site.SlotAsync("Pas de commande", Day.AddHours(9), 120);
        var live = Row(Day.AddHours(9), Day.AddHours(10), live: true);
        var board = new QualBoard { All = new() { live } };
        await site.Service.QualifyAsync(site.Admin, Anne, board, new[] { live }, new QualForm("NOPLAN"));
        await site.Service.RemoveAsync(site.Admin, Anne, board, live);
        await site.OpenPageAsync(live);
        Assert.NotNull(live.Slot);

        site.App.Clock.Now = Day.AddHours(11);
        var over = Row(live.Start, Day.AddHours(10).AddMinutes(30));
        await site.OpenPageAsync(over);
        Assert.True(over.NeedsCause);
    }

    // A removal refused because someone changed the cause leaves no trace.
    [Fact]
    public async Task A_removal_that_is_not_done_refuses_nothing()
    {
        using var site = await Site.OpenAsync();
        await site.SlotAsync("Pas de commande", Day.AddHours(7), 120);
        var mine = Row(Day.AddHours(7), Day.AddHours(8));
        var board = await site.OpenPageAsync(mine);
        var theirs = Row(mine.Start, mine.End);
        await site.Service.QualifyAsync(site.Admin, new("karim", "Karim", "PC-K"), await site.OpenPageAsync(theirs), new[] { theirs }, new QualForm("MECA"));
        await Assert.ThrowsAsync<QualificationClashException>(() => site.Service.RemoveAsync(site.Admin, Anne, board, mine));
        using var c = await site.App.Db.OpenAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM PlanCalendarRefusals"));
    }
}
