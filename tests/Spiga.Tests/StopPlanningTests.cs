using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// Maintenance > Planification des arrêts: the faults found by the audit of
// December 2026 (M1, M2, M6, M22, M23), so that they do not come back.
public class StopPlanningTests
{
    private static readonly DateTime Thursday = new(2026, 11, 19, 10, 0, 0);

    // M1: the browser's time field gives "02:15:00".
    [Theory]
    [InlineData("02:15:00", 2, 15)]
    [InlineData("09:30:45", 9, 30)]
    [InlineData("09:30:45.120", 9, 30)]
    [InlineData("14h30", 14, 30)]
    [InlineData("6", 6, 0)]
    public void A_time_with_seconds_is_a_time(string text, int hour, int minute)
        => Assert.Equal(Thursday.Date.AddHours(hour).AddMinutes(minute), PlanningBoard.At(Thursday, text));

    [Theory]
    [InlineData("09:30:75")]
    [InlineData("09::10")]
    [InlineData("09:30:10:10")]
    [InlineData("24:00:00")]
    [InlineData("")]
    public void What_is_not_a_time_is_refused(string text) => Assert.Null(PlanningBoard.At(Thursday, text));

    // M2: a slot of 45 min to 1 h, drawn wider than it lasts on a week, was
    // stretched to 8 h instead of moved.
    [Fact]
    public void A_short_slot_dragged_on_a_week_is_moved_with_its_length_and_its_hour()
    {
        var week = PlanningBoard.StartOf(Thursday, PlanRange.Week);
        var e = new MaintenanceEvent { MachineId = "PC01", PlannedStart = Thursday.Date.AddHours(9), DurationMinutes = 60 };
        foreach (var grabbed in Enum.GetValues<PlanDrag>())
        {
            var drag = PlanningBoard.DragOf(e, PlanRange.Week, week, grabbed);
            Assert.Equal((Thursday.Date.AddDays(1).AddHours(9), Thursday.Date.AddDays(1).AddHours(10)), PlanningBoard.Moved(e, PlanRange.Week, week, drag, 24.5 / 168));
        }
        // Long enough to have two edges, or on the day view: stretched as asked.
        e.DurationMinutes = 480;
        Assert.Equal(PlanDrag.End, PlanningBoard.DragOf(e, PlanRange.Week, week, PlanDrag.End));
        e.DurationMinutes = 45;
        Assert.Equal(PlanDrag.Start, PlanningBoard.DragOf(e, PlanRange.Day, PlanningBoard.StartOf(Thursday, PlanRange.Day), PlanDrag.Start));
    }

    private static PlanData Data(DateTime now, PlanRange range = PlanRange.Week) => new()
    {
        Now = now, Range = range, Start = PlanningBoard.StartOf(now, range), End = PlanningBoard.EndOf(PlanningBoard.StartOf(now, range), range),
        Plans = new() { new() { Id = 4, MachineId = "PC01", Task = "Couteaux", Kind = MaintenanceKind.Usage, IntervalBags = 100_000, LastDoneAt = now.AddDays(-9) } },
        BagsSince = new() { [4] = 1_612_565 },
    };

    // M6
    [Fact]
    public void A_usage_rule_past_its_bags_is_late_and_in_the_alerts()
    {
        var view = PlanningBoard.Build(Data(Thursday));
        Assert.Equal("1 préventif en retard", view.Maintenances.Sub);
        Assert.Equal(4, Assert.Single(view.Alerts).PlanId);
        Assert.StartsWith("Dépassée de", Assert.Single(view.Rules).StatusText);
    }

    // M22: at 01:00 the poste de nuit is on the day before.
    [Theory]
    [InlineData("2026-11-18T01:00", "Mar 17")]
    [InlineData("2026-11-18T06:00", "Mer 18")]
    [InlineData("2026-11-23T02:00", "Dim 22")]
    public void Today_is_the_column_where_now_is_drawn(string at, string column)
    {
        var view = PlanningBoard.Build(Data(DateTime.Parse(at)));
        Assert.Equal(column, Assert.Single(view.Columns, c => c.IsToday).Name);
        Assert.InRange(view.NowFrac, 0, 1);
        Assert.Equal(column, view.Columns[(int)(view.NowFrac * 7)].Name);
    }

    // M23, and « Annuler » after a deletion.
    [Fact]
    public async Task A_rule_done_ahead_of_its_slot_cancels_the_slot()
    {
        using var app = new TestApp(); // 17/11 10:00
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var service = new PlanningBoardService(live.Factory, app.Options, new AppSettings(), app.Clock);
        var author = new ChangeAuthor("admin", "Admin", "PC-TEST");
        var machines = await service.MachinesAsync(admin);
        var day = app.Clock.Now.Date;
        var rule = await service.SavePlanAsync(admin, author, machines, new PlanForm("CC01", "Graissage", MaintenanceKind.Calendar, "14", "60", day.AddDays(-20)), null);
        var past = await service.SaveEventAsync(admin, author, machines, new EventForm(SlotKind.Maintenance, "CC01", "Graissage", day, "08:00", day, "09:00"), null, rule.Id);
        var ahead = await service.SaveEventAsync(admin, author, machines, new EventForm(SlotKind.Maintenance, "CC01", "Graissage", day, "14:00:00", day, "15:00:00"), null, rule.Id);
        await service.MarkPlanDoneAsync(admin, author, rule, canValidate: true);

        var data = await service.LoadAsync(admin, machines, new[] { "CC01" }, PlanRange.Week, PlanningBoard.StartOf(day, PlanRange.Week));
        var left = Assert.Single(data.Events);
        Assert.Equal((past.Id, PlanStatus.Done), (left.Id, left.Status));
        Assert.DoesNotContain(data.Events, e => e.Id == ahead.Id);

        var stop = await service.SaveEventAsync(admin, author, machines, new EventForm(SlotKind.PlannedStop, "CC01", "Jour férié", day.AddDays(1), "06:00", day.AddDays(1), "14:00"), null, null);
        await service.DeleteAsync(admin, author, stop);
        await service.RestoreAsync(admin, author, stop);
        data = await service.LoadAsync(admin, machines, new[] { "CC01" }, PlanRange.Week, PlanningBoard.StartOf(day, PlanRange.Week));
        Assert.Contains(data.Events, e => e.Id == stop.Id && e.Status == PlanStatus.Planned);
    }

    // The board opens on the plan; the production database (seconds, or down)
    // comes after, and what it has not given yet is never shown as a figure.
    [Fact]
    public async Task The_plan_shows_before_the_production_is_read()
    {
        using var app = new TestApp();
        using var live = new LiveDb(); // machines only: production unreadable
        var admin = await app.SetupAdminAsync();
        var service = new PlanningBoardService(live.Factory, app.Options, new AppSettings(), app.Clock);
        var author = new ChangeAuthor("admin", "Admin", "PC-TEST");
        var machines = await service.MachinesAsync(admin);
        var day = app.Clock.Now.Date;
        var start = PlanningBoard.StartOf(day, PlanRange.Week);
        var rule = await service.SavePlanAsync(admin, author, machines, new PlanForm("CC01", "Courroie", MaintenanceKind.Usage, "1000", "60", day.AddDays(-20)), null);

        var data = await service.ReadPlanAsync(admin, machines, new[] { "CC01" }, PlanRange.Week, start, null);
        var view = PlanningBoard.Build(data);
        Assert.Equal("Lecture…", view.Sectors.Single().Rows.Single().StateText);
        Assert.Equal("Calcul…", Assert.Single(view.Rules).StatusText);
        Assert.Contains("en calcul", view.Maintenances.Sub);

        foreach (var part in service.ProductionParts(admin, data))
            await part();
        view = PlanningBoard.Build(data);
        Assert.False(data.Pending);
        Assert.NotNull(data.ProductionError);
        Assert.Equal("Sans données", view.Sectors.Single().Rows.Single().StateText);
        Assert.Equal("Usage non lu", Assert.Single(view.Rules).StatusText);

        // Read again: the bags already counted stay, unless the rule was done since.
        data.BagsSince[rule.Id] = 1200;
        Assert.Contains(PlanningBoard.Build(await service.ReadPlanAsync(admin, machines, new[] { "CC01" }, PlanRange.Week, start, data)).Rules, r => r.StatusText.StartsWith("Dépassée"));
        await service.MarkPlanDoneAsync(admin, author, rule, canValidate: true);
        Assert.Contains(PlanningBoard.Build(await service.ReadPlanAsync(admin, machines, new[] { "CC01" }, PlanRange.Week, start, data)).Rules, r => r.StatusText == "Calcul…");
    }

    [Fact]
    public void Alerts_are_grouped_by_line_the_most_serious_line_first()
    {
        var groups = PlanningBoard.ByLine(new[]
        {
            new PlanAlert("PC01", "chevauchement", "orange"), new PlanAlert("CC01", "pendant un ordre", "warn"), new PlanAlert("CC02", "retard", "bad"),
            new PlanAlert("CC01", "pendant un autre", "warn"), new PlanAlert("CC02", "non validée", "orange"),
        });
        Assert.Equal(new[] { ("CC02", 2), ("PC01", 1), ("CC01", 2) }, groups.Select(g => (g.Key, g.Count())));
        Assert.Equal("retard", groups[0].First().Text);
    }
}
