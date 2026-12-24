using Dapper;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// Time without any snapshot of a line (StatsViewer silent for it: machine
// off, network down) is stop time in the TRS, like a frozen counter, until
// it is qualified "Planifié" (RIC1, 04/12 17:53 -> 07/12 11:09 left its TRS
// untouched). A silence across which the counter moved stays out: bags were
// made at an unknown time in it.
[Collection("ProductionDayCache")]
public class SilenceTests
{
    private const string Article = "000000000COUSCOUSFIN"; // 12 bags/min in Products
    private static readonly DateTime Day = SnapshotDb.Day;

    private static AppSettings Settings() => new() { DataStartDate = Day.AddDays(-10), PlannedBreaks = new() };

    // RIC1: 10 bags/min from Day-8h to Day 08:00, silent until 20:00, then a
    // new production (or, with sameProduction, the same one counting on) to
    // Day+30h; with comesBack false, silent from 08:00 on.
    private static SnapshotDb Plant(bool comesBack = true, bool sameProduction = false)
    {
        var live = new SnapshotDb();
        using var c = live.Open();
        c.Execute("INSERT INTO Machines VALUES ('RIC1','RIC A PC','','Pate courte','',1)");
        var first = SnapshotDb.Production("RIC1", Article, Day.AddHours(-8));
        var tot = Snapshots(c, first, Day.AddHours(-8), Day.AddHours(8), 0);
        if (comesBack)
        {
            var second = sameProduction ? first : SnapshotDb.Production("RIC1", Article, Day.AddHours(20));
            Snapshots(c, second, Day.AddHours(20), Day.AddHours(30), sameProduction ? tot : 0);
        }
        return live;
    }

    private static int Snapshots(Microsoft.Data.Sqlite.SqliteConnection c, string id, DateTime from, DateTime to, int tot, int bags = 20)
    {
        for (var t = from.AddMinutes(2); t <= to; t = t.AddMinutes(2))
        {
            tot += bags;
            c.Execute(@"INSERT INTO produzione (ID_produzione, numero_linea, tempo_inizio, tempo_fine, terminata, codice_articolo, operatore, turno, linea_produzione,
                    peso_netto_impostato, totale_confezioni, confezioni_sotto_toll, confezioni_ok, confezioni_sopra_toll, confezioni_indeterminate, media_totale, espulsi_metal)
                VALUES (@id, 'RIC1', @start, @t, 0, @article, '', 0, 'RIC1', 1000, @tot, 0, @tot, 0, 0, 1010, 0)",
                new { id, start = SnapshotDb.Text(from), t = SnapshotDb.Text(t), article = Article, tot });
        }
        return tot;
    }

    private static async Task<List<ProductionBucket>> DayAsync(SnapshotDb live, TestApp app)
    {
        ProductionRepository.ClearDayCache();
        return await new ProductionRepository(live.Factory, app.AppData, Settings()).GetLotsAsync("RIC1", Day, Day.AddDays(1));
    }

    private static double? Trs(List<ProductionBucket> day) => KpiCalculator.Summarize(day, KpiCalculator.AvailabilityPercent(day)).TrsPercent;

    [Fact]
    public async Task A_silent_line_is_stopped_until_the_silence_is_qualified_planned()
    {
        using var live = Plant();
        using var app = new TestApp();

        var day = await DayAsync(live, app);
        // The whole day is required time, 08:00 -> 20:00 stopped.
        Assert.Equal(24 * 60, day.Sum(b => b.ObservedMinutes), 3);
        for (var h = 9; h < 20; h++)
        {
            var hour = day.Where(b => b.StartTime == Day.AddHours(h)).ToList();
            Assert.Equal(60, hour.Sum(b => b.ObservedMinutes), 3);
            Assert.Equal(0, hour.Sum(b => b.RunMinutes));
        }
        // Ran half the day at 10/min of 12: about 42 %, not the 83 % of the hours it sent data.
        Assert.InRange(Trs(day)!.Value, 40, 44);

        // Read back from the stored day: same.
        var stored = await DayAsync(live, app);
        Assert.Equal(day.Sum(b => b.ObservedMinutes), stored.Sum(b => b.ObservedMinutes), 3);

        // Qualified "Pas de production prévue": planned, out of the TRS.
        await new PlanningRepository(app.AppData, live.Factory).SaveQualificationAsync(new StopQualification
        {
            MachineId = "RIC1", StopStart = Day.AddHours(8), StopEnd = Day.AddHours(20), ShiftDate = Day, ShiftId = 1, Team = "Equipe A", CauseCode = "NOPLAN",
        });
        var planned = await DayAsync(live, app);
        Assert.Equal(12 * 60, planned.Sum(b => b.PlannedStopMinutes), 3);
        Assert.InRange(Trs(planned)!.Value, 81, 85);
    }

    // "Pas de production prévue" set from the day before to next week: the
    // line coming back to work inside it counts (run time, bags, TRS), its
    // stops in it stay out of the TRS.
    [Fact]
    public async Task Production_inside_a_long_no_production_window_counts_and_its_stops_do_not()
    {
        using var live = Plant();
        using var app = new TestApp();
        var unplanned = await DayAsync(live, app);

        await new PlanningRepository(app.AppData, live.Factory).SaveQualificationAsync(new StopQualification
        {
            MachineId = "RIC1", StopStart = Day.AddDays(-1), StopEnd = Day.AddHours(8), ExpectedEnd = Day.AddDays(7),
            ShiftDate = Day.AddDays(-1), ShiftId = 1, Team = "Equipe A", CauseCode = "NOPLAN",
        });
        var day = await DayAsync(live, app);

        // Same production, same run time: nothing of it is planned.
        Assert.Equal(unplanned.Sum(b => b.TotalBags), day.Sum(b => b.TotalBags));
        Assert.Equal(unplanned.Sum(b => b.RunMinutes), day.Sum(b => b.RunMinutes), 3);
        Assert.All(day.Where(b => b.RunMinutes >= 59), b => Assert.Equal(0, b.PlannedStopMinutes));
        // Only the stopped 08:00 -> 20:02 is planned: TRS on the hours it was required to run.
        Assert.Equal(day.Sum(b => b.ObservedMinutes - b.RunMinutes), day.Sum(b => b.PlannedStopMinutes), 3);
        Assert.InRange(Trs(day)!.Value, 81, 85);
    }

    [Fact]
    public async Task A_line_still_silent_is_stopped_up_to_now()
    {
        using var live = Plant(comesBack: false);
        using var app = new TestApp();
        var day = await DayAsync(live, app);
        Assert.Equal(24 * 60, day.Sum(b => b.ObservedMinutes), 3);
        Assert.Equal(8 * 60, day.Sum(b => b.RunMinutes), 3);
    }

    [Fact]
    public async Task A_silence_the_counter_moved_across_is_left_out()
    {
        using var live = Plant(sameProduction: true);
        using var app = new TestApp();
        var day = await DayAsync(live, app);
        // 00:00 -> 08:00 and 20:02 -> 24:00 (the interval ending the silence
        // goes with it).
        Assert.Equal(12 * 60 - 2, day.Sum(b => b.ObservedMinutes), 3);
    }

    [Fact]
    public async Task A_silence_started_long_before_the_range_is_listed_as_a_stop_without_data()
    {
        using var live = Plant();
        using var app = new TestApp();
        var repository = new ProductionRepository(live.Factory, app.AppData, Settings());
        var segments = await repository.GetLineSegmentsAsync(new[] { "RIC1" }, Day.AddHours(19), Day.AddHours(21));
        Assert.Contains(segments, s => s.State == LineState.NoData && s.StartTime == Day.AddHours(8) && s.EndTime == Day.AddHours(20).AddMinutes(2));
    }

    // A silence ended by a new production: stopped time in the TRS, and in the
    // list of stops from wherever it is read (it was left out when the
    // reading began less than 6 h before it).
    [Theory]
    [InlineData(6)]
    [InlineData(19)]
    public async Task A_silence_ended_by_a_new_production_is_a_stop_from_wherever_it_is_read(int hour)
    {
        using var live = Plant();
        using var app = new TestApp();
        var segments = await new ProductionRepository(live.Factory, app.AppData, Settings()).GetLineSegmentsAsync(new[] { "RIC1" }, Day.AddHours(hour), Day.AddHours(21));
        Assert.DoesNotContain(segments, s => s.State == LineState.Unplaced);
        var silence = Assert.Single(segments, s => s.State == LineState.NoData);
        Assert.Equal((Day.AddHours(8), Day.AddHours(20).AddMinutes(2)), (silence.StartTime, silence.EndTime));
    }

    // The same production counted on during the silence: bags at an unknown time, no stop.
    [Fact]
    public async Task A_silence_the_counter_moved_across_is_no_stop()
    {
        using var live = Plant(sameProduction: true);
        using var app = new TestApp();
        var segments = await new ProductionRepository(live.Factory, app.AppData, Settings()).GetLineSegmentsAsync(new[] { "RIC1" }, Day.AddHours(6), Day.AddHours(21));
        Assert.Single(segments, s => s.State == LineState.Unplaced);
        Assert.DoesNotContain(segments, s => s.State is LineState.NoData or LineState.Stopped);
    }

    // The counter stands still from 08:00 to 11:00. The list was read at
    // 09:00 and the cause given at 12:00: with the real end of the stop.
    [Fact]
    public async Task A_cause_given_from_an_old_list_is_saved_with_the_end_of_today()
    {
        using var live = Plant(comesBack: false);
        using (var c = live.Open())
        {
            var id = SnapshotDb.Production("RIC1", Article, Day.AddHours(-8));
            var tot = c.ExecuteScalar<int>("SELECT MAX(totale_confezioni) FROM produzione WHERE numero_linea = 'RIC1'");
            Snapshots(c, id, Day.AddHours(8), Day.AddHours(11), tot, bags: 0);
            Snapshots(c, id, Day.AddHours(11), Day.AddHours(12), tot);
        }
        using var app = new TestApp();
        app.Clock.Now = Day.AddHours(12);
        var admin = await app.SetupAdminAsync();
        var settings = Settings();
        var service = new Spiga.UI.Services.StopQualificationService(live.Factory, app.Options, settings, new TeamScheduleService(settings), app.Clock);
        var row = new Spiga.UI.Services.QualRow
        {
            MachineId = "RIC1", MachineName = "RIC A", Start = Day.AddHours(8), RunStart = Day.AddHours(8), End = Day.AddHours(9),
            ShiftDate = Day, ShiftId = 1, Team = "Equipe A", IsLive = true,
        };
        await service.QualifyAsync(admin, new ChangeAuthor("maint", "Maintenance", "PC"), new Spiga.UI.Services.QualBoard { All = new() { row } }, new[] { row },
            new Spiga.UI.Services.QualForm("MECA"));
        var saved = Assert.Single(await new PlanningRepository(app.AppData, live.Factory).GetQualificationsAsync(Day, Day.AddDays(1)));
        Assert.Equal((Day.AddHours(8), Day.AddHours(11)), (saved.StopStart, saved.StopEnd));
    }
}
