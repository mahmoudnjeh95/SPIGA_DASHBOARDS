using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels;

namespace Spiga.Tests;

// The web Historique, its exports and the synthesis count production days
// (06:00 to 06:00), as every other web screen, and so does the Historique of
// the Windows app; its dashboard keeps calendar days (the default of PeriodRanges and ProductionReport).
public class ProductionDaysTests
{
    // One bucket of 10 bags every hour of [from, to).
    private static List<ProductionBucket> Hourly(DateTime from, DateTime to)
    {
        var lots = new List<ProductionBucket>();
        for (var t = from; t < to; t = t.AddHours(1))
            lots.Add(new ProductionBucket
            {
                MachineId = "CC01", ProductionId = "P", StartTime = t, EndTime = t.AddHours(1), ShiftId = KpiCalculator.CurrentShiftId(t),
                TargetNetWeight = 500, TotalBags = 10, BagsInTolerance = 10, ObservedMinutes = 60, RunMinutes = 60,
            });
        return lots;
    }

    private static ProductionReport Report(DateTime first, DateTime last, int dayStart)
    {
        var settings = new AppSettings();
        var (from, to) = dayStart == 0 ? (first, last.AddDays(1)) : Period.RangeOf(first, last);
        return ProductionReport.Build(Hourly(from, to), new[] { new Machine { MachineId = "CC01", MachineName = "CC01" } },
            Array.Empty<HistoryRow>(), new TeamScheduleService(settings), settings, from, to, "", dayStart);
    }

    // Dates chosen in the Historique of the Windows app: the range of the web.
    [Fact]
    public void Chosen_dates_run_from_06_to_06_in_any_order()
    {
        var (first, last) = (new DateTime(2025, 3, 5), new DateTime(2025, 3, 7));
        var range = (new DateTime(2025, 3, 5, 6, 0, 0), new DateTime(2025, 3, 8, 6, 0, 0));
        Assert.Equal(range, PeriodRanges.DayRange(first, last));
        Assert.Equal(range, PeriodRanges.DayRange(last, first));
        Assert.Equal(range, Period.RangeOf(first, last));
    }

    // Past dates: Build stops the steps at the present moment.
    [Theory]
    [InlineData("2025-03-05", "2025-03-05", TimeGrain.Day, 1)]
    [InlineData("2025-03-05", "2025-04-10", TimeGrain.Day, 37)]
    [InlineData("2025-01-01", "2025-05-14", TimeGrain.Week, 20)]
    [InlineData("2024-06-15", "2025-05-14", TimeGrain.Month, 12)]
    public void The_steps_of_a_report_add_up_to_its_total(string first, string last, TimeGrain grain, int steps)
    {
        var report = Report(DateTime.Parse(first), DateTime.Parse(last), PeriodRanges.DayStartHour);
        Assert.Equal(grain, report.Grain);
        Assert.Equal(steps, report.Steps.Count);
        Assert.Equal(report.Summary.TotalBags, report.Steps.Sum(s => s.Kpis.TotalBags));
        Assert.Equal(report.Summary.TotalBags, report.Teams.Sum(s => s.Kpis.TotalBags));
        Assert.All(report.Steps, s => Assert.True(s.Kpis.TotalBags > 0, s.Label));
        Assert.Equal("journées de production, de 06 h à 06 h", report.DayRule);
    }

    // A single day is drawn by hour; twelve months never show a month twice.
    [Fact]
    public void The_charts_of_a_report_have_steps_that_can_be_told_apart()
    {
        var day = Report(new DateTime(2025, 3, 5), new DateTime(2025, 3, 5), PeriodRanges.DayStartHour);
        Assert.Equal((TimeGrain.Hour, 24), (day.ChartGrain, day.ChartSteps.Count));
        Assert.Equal(day.Summary.TotalBags, day.ChartSteps.Sum(s => s.Lots.Sum(l => l.TotalBags)));
        var year = Report(new DateTime(2024, 6, 15), new DateTime(2025, 6, 14), PeriodRanges.DayStartHour);
        Assert.Equal((TimeGrain.Month, 13), (year.ChartGrain, year.ChartSteps.Count));
        Assert.Equal(13, year.ChartSteps.Select(s => s.Label).Distinct().Count());
    }

    [Fact]
    public void Hour_steps_add_up_too()
    {
        var (from, to) = Period.RangeOf(new DateTime(2025, 3, 5), new DateTime(2025, 3, 5));
        var steps = PeriodRanges.Group(Hourly(from, to), from, to, TimeGrain.Hour, new DateTime(2026, 1, 1), PeriodRanges.DayStartHour);
        Assert.Equal(24, steps.Count);
        Assert.Equal(240, steps.Sum(s => s.Lots.Sum(l => l.TotalBags)));
    }

    [Fact]
    public void Data_starting_at_midnight_keeps_its_first_night()
    {
        var from = new DateTime(2025, 3, 5);
        var to = new DateTime(2025, 3, 8, 6, 0, 0);
        var steps = PeriodRanges.Group(Hourly(from, to), from, to, TimeGrain.Day, new DateTime(2026, 1, 1), PeriodRanges.DayStartHour);
        Assert.Equal((to - from).TotalHours * 10, steps.Sum(s => s.Lots.Sum(l => l.TotalBags)));
    }

    // At 01:00 the day in progress is still the one before: no empty day at the end.
    [Fact]
    public void The_chart_stops_at_the_production_day_in_progress()
    {
        var now = new DateTime(2025, 12, 23, 1, 0, 0);
        var (from, to) = PeriodRanges.Get(DashboardPeriod.Month, now);
        var steps = PeriodRanges.Group(Hourly(from, now), from, to, TimeGrain.Day, now, PeriodRanges.DayStartHour);
        Assert.Equal(new DateTime(2025, 12, 22), steps[^1].Key);
    }

    [Fact]
    public void The_synthesis_of_the_month_is_the_cumul_of_the_month()
    {
        foreach (var now in new[] { new DateTime(2025, 12, 1, 3, 0, 0), new DateTime(2025, 12, 23, 12, 0, 0) })
        {
            var (from, to, _) = PeriodRanges.Synthesis(SynthesisPeriod.Month, now, PeriodRanges.DayStartHour);
            Assert.Equal(PeriodRanges.Get(DashboardPeriod.Month, now), (from, to));
        }
        Assert.Equal("novembre 2025", PeriodRanges.Synthesis(SynthesisPeriod.Month, new DateTime(2025, 12, 1, 3, 0, 0), 6).Label);
        // The night of the new year still belongs to the year that ends.
        Assert.Equal("Année 2025", PeriodRanges.Synthesis(SynthesisPeriod.Year, new DateTime(2026, 1, 1, 3, 0, 0), 6).Label);
    }

    [Fact]
    public void The_WPF_dashboard_keeps_calendar_days()
    {
        var now = new DateTime(2025, 12, 1, 3, 0, 0);
        Assert.Equal((new DateTime(2025, 12, 1), new DateTime(2025, 12, 2), "décembre 2025"), PeriodRanges.Synthesis(SynthesisPeriod.Month, now));
        Assert.Equal("", Report(new DateTime(2025, 3, 5), new DateTime(2025, 3, 5), 0).DayRule);
    }

    [Fact]
    public void A_search_without_data_shows_the_target_of_the_machine_and_no_availability()
    {
        var settings = new AppSettings();
        var report = ProductionReport.Build(Array.Empty<ProductionBucket>(), new[] { new Machine { MachineId = "CC01" } }, Array.Empty<HistoryRow>(),
            new TeamScheduleService(settings), settings, new DateTime(2025, 3, 5, 6, 0, 0), new DateTime(2025, 3, 6, 6, 0, 0), "", 6);
        Assert.Equal(settings.TrsTarget("CC01"), report.TrsTarget);
        Assert.False(report.HasData);
    }

    // A line without a connected machine: « cible 85 % » was nobody's target.
    [Fact]
    public void Without_a_machine_no_target_is_shown()
    {
        var settings = new AppSettings();
        var report = ProductionReport.Build(Array.Empty<ProductionBucket>(), Array.Empty<Machine>(), Array.Empty<HistoryRow>(),
            new TeamScheduleService(settings), settings, new DateTime(2025, 3, 5, 6, 0, 0), new DateTime(2025, 3, 6, 6, 0, 0), "", 6);
        Assert.Null(report.TrsTarget);
        Assert.Null(Fmt.TargetHint(report.TrsTarget));
        Assert.Null(TrsBand.TargetOf(Array.Empty<TrsBand>()));
        Assert.Equal(KpiSeverity.Unknown, TrsBand.SeverityOf(null, 50));
        Assert.Equal(45, TrsBand.TargetOf(new[] { settings.TrsBandFor("CC01") }));
        // The unlisted machine keeps the documented default (Paramètres: « Vide = 85 % »).
        Assert.Equal(AppSettings.DefaultTrsTarget, TrsBand.TargetOf(new[] { settings.TrsBandFor("NEW1") }));
    }
}
