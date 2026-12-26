using Spiga.Core;
using Spiga.Core.Plant;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// The figures the plant reads every day: postes and production days, TRS
// and its D x P x Q, colour bands, planned breaks, periods and the French
// number formats. Pure functions, checked at their limits.
public class CalculationTests
{
    // ---------- postes and production days ----------

    [Theory]
    [InlineData(0, 0, 3)]
    [InlineData(5, 59, 3)]
    [InlineData(6, 0, 1)]
    [InlineData(13, 59, 1)]
    [InlineData(14, 0, 2)]
    [InlineData(21, 59, 2)]
    [InlineData(22, 0, 3)]
    [InlineData(23, 59, 3)]
    public void The_poste_changes_exactly_at_6_14_and_22(int hour, int minute, int shift)
    {
        var t = new DateTime(2026, 11, 17, hour, minute, 0);
        Assert.Equal(shift, Shifts.At(t));
        Assert.Equal(shift, KpiCalculator.CurrentShiftId(t));
    }

    [Theory]
    [InlineData("2026-11-17 05:59:59", "2026-11-16")]
    [InlineData("2026-11-17 06:00:00", "2026-11-17")]
    [InlineData("2026-11-17 23:59:59", "2026-11-17")]
    [InlineData("2027-01-01 03:00:00", "2026-12-31")]
    [InlineData("2028-03-01 02:00:00", "2028-02-29")]
    public void The_night_poste_belongs_to_the_day_it_started(string time, string day)
    {
        Assert.Equal(DateTime.Parse(day), Shifts.ProductionDate(DateTime.Parse(time)));
    }

    [Fact]
    public void Every_poste_lasts_eight_hours_and_they_chain_without_gap()
    {
        var day = new DateTime(2026, 11, 17);
        Assert.Equal(day.AddHours(6), Shifts.Start(day, 1));
        Assert.Equal(Shifts.Start(day, 1).AddHours(8), Shifts.Start(day, 2));
        Assert.Equal(Shifts.Start(day, 2).AddHours(8), Shifts.Start(day, 3));
        Assert.Equal(Shifts.Start(day, 3).AddHours(8), Shifts.Start(day.AddDays(1), 1));
        foreach (var s in Shifts.All)
        {
            Assert.Equal(KpiCalculator.ShiftStartHour(s), Shifts.Start(day, s).Hour);
            Assert.Equal(KpiCalculator.ShiftName(s), Shifts.Label(s));
            Assert.Equal(KpiCalculator.ShiftTimeRange(s), Shifts.Hours(s));
            Assert.Equal(s, Shifts.At(Shifts.Start(day, s)));
        }
        Assert.Equal("Poste 9", Shifts.Label(9));
    }

    // ---------- TRS ----------

    private static ProductionBucket Bucket(long bags, long ok, double observed, double run, double rate, double plannedStop = 0, long under = 0, long over = 0)
        => new()
        {
            MachineId = "PC01",
            ProductionId = "P1",
            StartTime = new DateTime(2026, 11, 17, 8, 0, 0),
            EndTime = new DateTime(2026, 11, 17, 9, 0, 0),
            ShiftId = 1,
            TotalBags = bags,
            BagsInTolerance = ok,
            BagsUnderTolerance = under,
            BagsOverTolerance = over,
            ObservedMinutes = observed,
            RunMinutes = run,
            PlannedStopMinutes = plannedStop,
            SteadyBags = bags,
            SteadyMinutes = run,
            NominalRate = rate,
            IdealMinutes = rate > 0 ? bags / rate : 0,
            RatedRunMinutes = rate > 0 ? run : 0,
        };

    [Fact]
    public void A_perfect_hour_is_100_percent_everywhere()
    {
        var b = Bucket(bags: 600, ok: 600, observed: 60, run: 60, rate: 10);
        var lots = new[] { b };
        var availability = KpiCalculator.AvailabilityPercent(lots);
        Assert.Equal(100, availability);
        Assert.Equal(1, b.UsefulMinutes / 60, 6);
    }

    [Fact]
    public void Availability_leaves_the_planned_stops_out_and_never_exceeds_100()
    {
        // 60 min observed, 20 min planned break, ran 40 min: 100 %.
        Assert.Equal(100, KpiCalculator.AvailabilityPercent(new[] { Bucket(400, 400, 60, 40, 10, plannedStop: 20) }));
        // Ran 30 of the 40 required: 75 %.
        Assert.Equal(75, KpiCalculator.AvailabilityPercent(new[] { Bucket(300, 300, 60, 30, 10, plannedStop: 20) }));
        // More run than required (data overlap): capped.
        Assert.Equal(100, KpiCalculator.AvailabilityPercent(new[] { Bucket(700, 700, 60, 70, 10) }));
        Assert.Equal(0, KpiCalculator.AvailabilityPercent(Array.Empty<ProductionBucket>()));
    }

    [Fact]
    public void Availability_of_a_cumul_counts_the_rated_lines_only_when_there_are_some()
    {
        var rated = Bucket(300, 300, 60, 30, 10);
        var unrated = Bucket(600, 600, 60, 60, 0);
        Assert.Equal(50, KpiCalculator.AvailabilityPercent(new[] { rated, unrated }));
        Assert.Equal(100, KpiCalculator.AvailabilityPercent(new[] { unrated }));
    }

    [Fact]
    public void Average_speed_uses_steady_running_and_falls_back_to_producing_minutes()
    {
        Assert.Equal(10, KpiCalculator.AverageSpeed(new[] { Bucket(600, 600, 60, 60, 10) }));
        var unsteady = Bucket(90, 90, 60, 9, 10);
        unsteady.SteadyMinutes = 0;
        unsteady.SteadyBags = 0;
        Assert.Equal(10, KpiCalculator.AverageSpeed(new[] { unsteady }));
        Assert.Null(KpiCalculator.AverageSpeed(new[] { Bucket(0, 0, 60, 0, 10) }));
        Assert.Null(KpiCalculator.AverageSpeed(Array.Empty<ProductionBucket>()));
    }

    [Fact]
    public void Weighted_average_weight_weighs_by_bags()
    {
        var a = Bucket(100, 100, 60, 60, 10);
        a.WeightParts.Add(new WeightPart("P1", 1000, 100, 100 * 1002.0));
        var b = Bucket(300, 300, 60, 60, 10);
        b.WeightParts.Add(new WeightPart("P1", 1000, 300, 300 * 1006.0));
        Assert.Equal(1005, KpiCalculator.WeightedAverageWeight(new[] { a, b })!.Value, 6);
        Assert.Null(KpiCalculator.WeightedAverageWeight(new[] { Bucket(10, 10, 60, 60, 10) }));
        Assert.Equal(1005, KpiCalculator.ProductionAverageWeight(new[] { a, b }, "P1", 1000)!.Value, 6);
        Assert.Null(KpiCalculator.ProductionAverageWeight(new[] { a, b }, "P1", 500));
        Assert.Null(KpiCalculator.ProductionAverageWeight(new[] { a, b }, "P2", 1000));
    }

    [Fact]
    public void Daily_totals_group_by_calendar_day_and_by_poste_day_for_the_night()
    {
        var night1 = Bucket(100, 100, 60, 60, 10);
        night1.ShiftId = 3; night1.StartTime = new DateTime(2026, 11, 17, 23, 0, 0);
        var night2 = Bucket(50, 50, 60, 60, 10);
        night2.ShiftId = 3; night2.StartTime = new DateTime(2026, 11, 18, 2, 0, 0);
        var lots = new[] { night1, night2 };
        Assert.Equal(2, KpiCalculator.ByDay(lots).Count);
        var byPoste = Assert.Single(KpiCalculator.ByDayForShift(lots, 3));
        Assert.Equal(new DateTime(2026, 11, 17), byPoste.Date);
        Assert.Equal(150, byPoste.TotalBags);
        Assert.Empty(KpiCalculator.ByDayForShift(lots, 1));
    }

    [Fact]
    public void Conformity_is_under_eight_percent_out_of_tolerance()
    {
        Assert.True(Bucket(100, 93, 60, 60, 10, under: 4, over: 3).IsConform);
        Assert.False(Bucket(100, 92, 60, 60, 10, under: 4, over: 4).IsConform);
        Assert.False(Bucket(0, 0, 60, 0, 10).IsConform);
    }

    // ---------- colour bands ----------

    [Theory]
    [InlineData(null, KpiSeverity.Unknown)]
    [InlineData(80.0, KpiSeverity.Good)]
    [InlineData(79.99, KpiSeverity.Warning)]
    [InlineData(70.0, KpiSeverity.Warning)]
    [InlineData(69.99, KpiSeverity.Bad)]
    [InlineData(0.0, KpiSeverity.Bad)]
    [InlineData(150.0, KpiSeverity.Good)]
    public void Trs_band_is_green_from_the_target_orange_from_the_tolerance(double? trs, KpiSeverity expected)
    {
        var band = TrsBand.ForTarget(80, tolerance: 10);
        Assert.Equal(expected, band.Severity(trs));
        Assert.Equal(expected, KpiCalculator.TrsSeverity(trs, band));
    }

    [Fact]
    public void A_tolerance_larger_than_the_target_never_gives_a_negative_band()
    {
        Assert.Equal(0, TrsBand.ForTarget(5, tolerance: 50).OrangeFrom);
        var avg = TrsBand.Average(new[] { new TrsBand(80, 70), new TrsBand(60, 40) });
        Assert.Equal(70, avg.Target);
        Assert.Equal(55, avg.OrangeFrom);
        Assert.Equal(TrsBand.Default, TrsBand.Average(Array.Empty<TrsBand>()));
    }

    // ---------- planned breaks ----------

    private static PlannedBreak Break(int h, int m, int minutes) => new() { Start = new TimeSpan(h, m, 0), DurationMinutes = minutes };

    [Fact]
    public void Break_windows_are_sorted_and_overlaps_merged()
    {
        var windows = BreakSchedule.DayWindows(new[] { Break(13, 40, 20), Break(10, 0, 20), Break(10, 10, 20), Break(12, 0, 0) });
        Assert.Equal(new[] { (36000, 37800), (49200, 50400) }, windows);
        Assert.Equal("10:00-10:30, 13:40-14:00", BreakSchedule.Describe(new[] { Break(13, 40, 20), Break(10, 0, 20), Break(10, 10, 20) }));
        Assert.Equal("aucune", BreakSchedule.Describe(Array.Empty<PlannedBreak>()));
    }

    [Fact]
    public void Overlap_counts_the_minutes_inside_breaks_even_across_midnight()
    {
        var windows = BreakSchedule.DayWindows(new[] { Break(23, 50, 20), Break(10, 0, 20) });
        var day = new DateTime(2026, 11, 17);
        Assert.Equal(20, BreakSchedule.OverlapMinutes(windows, day.AddHours(9), day.AddHours(11)));
        Assert.Equal(10, BreakSchedule.OverlapMinutes(windows, day.AddHours(10).AddMinutes(10), day.AddHours(11)));
        Assert.Equal(20, BreakSchedule.OverlapMinutes(windows, day.AddHours(23), day.AddDays(1).AddHours(1)));
        Assert.Equal(10, BreakSchedule.OverlapMinutes(windows, day.AddDays(1), day.AddDays(1).AddHours(1)));
        Assert.Equal(0, BreakSchedule.OverlapMinutes(windows, day.AddHours(11), day.AddHours(9)));
        // 00:00-00:10 (break of the evening before) + 10:00-10:20 + 23:50-00:10.
        Assert.Equal(50, BreakSchedule.OverlapMinutes(windows, day, day.AddDays(1).AddHours(6)), 6);
    }

    [Fact]
    public void Outside_returns_the_complement_of_the_breaks()
    {
        var windows = BreakSchedule.DayWindows(new[] { Break(10, 0, 20) });
        var day = new DateTime(2026, 11, 17);
        var pieces = BreakSchedule.Outside(windows, day.AddHours(9), day.AddHours(11));
        Assert.Equal(new[] { (day.AddHours(9), day.AddHours(10)), (day.AddHours(10).AddMinutes(20), day.AddHours(11)) }, pieces);
        var total = pieces.Sum(p => (p.End - p.Start).TotalMinutes) + BreakSchedule.OverlapMinutes(windows, day.AddHours(9), day.AddHours(11));
        Assert.Equal(120, total, 6);
    }

    [Fact]
    public void The_break_in_progress_ends_at_its_end_even_after_midnight()
    {
        var windows = BreakSchedule.DayWindows(new[] { Break(23, 50, 20) });
        var day = new DateTime(2026, 11, 17);
        Assert.Equal(day.AddDays(1).AddMinutes(10), BreakSchedule.CurrentEnd(windows, day.AddDays(1).AddMinutes(5)));
        Assert.Equal(day.AddDays(1).AddMinutes(10), BreakSchedule.CurrentEnd(windows, day.AddHours(23).AddMinutes(50)));
        Assert.Null(BreakSchedule.CurrentEnd(windows, day.AddDays(1).AddMinutes(10)));
    }

    // A break across midnight (23:50 + 30 min) and one just after it (00:10
    // + 10 min) overlap from 00:10 to 00:20; that time must count once.
    [Fact]
    public void A_break_across_midnight_and_an_early_break_are_not_counted_twice()
    {
        var windows = BreakSchedule.DayWindows(new[] { Break(23, 50, 30), Break(0, 10, 10) });
        var day = new DateTime(2026, 11, 17);
        Assert.Equal(30, BreakSchedule.OverlapMinutes(windows, day.AddHours(23), day.AddDays(1).AddHours(1)), 6);
        Assert.Single(windows);
    }

    [Fact]
    public void A_break_across_midnight_keeps_the_early_breaks_it_does_not_reach()
    {
        // 23:50 + 20 min ends at 00:10; the 00:30 break stays its own.
        var windows = BreakSchedule.DayWindows(new[] { Break(23, 50, 20), Break(0, 30, 10) });
        Assert.Equal(2, windows.Count);
        var day = new DateTime(2026, 11, 17);
        Assert.Equal(30, BreakSchedule.OverlapMinutes(windows, day.AddHours(23), day.AddDays(1).AddHours(1)), 6);
    }

    [Fact]
    public void A_break_across_midnight_absorbs_every_early_break_it_covers()
    {
        // 23:00 + 120 min covers 00:10-00:20 and 00:40-01:10 (which ends after it).
        var windows = BreakSchedule.DayWindows(new[] { Break(23, 0, 120), Break(0, 10, 10), Break(0, 40, 30) });
        Assert.Single(windows);
        var day = new DateTime(2026, 11, 17);
        Assert.Equal(130, BreakSchedule.OverlapMinutes(windows, day.AddHours(22), day.AddDays(1).AddHours(2)), 6);
    }

    // ---------- periods ----------

    private static readonly DateTime Noon = new(2026, 11, 17, 12, 0, 0);
    private static readonly DateTime Night = new(2026, 11, 18, 1, 0, 0);

    [Fact]
    public void Today_after_midnight_is_still_the_production_day_of_the_night_poste()
    {
        var p = Period.Today(Night);
        Assert.Equal((new DateTime(2026, 11, 17), new DateTime(2026, 11, 17)), p.Days(Night));
        Assert.Equal((new DateTime(2026, 11, 17, 6, 0, 0), new DateTime(2026, 11, 18, 6, 0, 0)), p.Range(Night));
        Assert.True(p.IncludesNow(Night));
        Assert.Contains("poste de nuit en cours", p.Label(Night));
        // The calendar range reaches the present moment.
        var (_, to) = p.CalendarRange(Night);
        Assert.True(to > Night);
    }

    [Theory]
    [InlineData(PeriodKind.Today, "2026-11-17", "2026-11-17")]
    [InlineData(PeriodKind.Yesterday, "2026-11-16", "2026-11-16")]
    [InlineData(PeriodKind.Last7Days, "2026-11-11", "2026-11-17")]
    [InlineData(PeriodKind.Month, "2026-11-01", "2026-11-17")]
    [InlineData(PeriodKind.Last3Months, "2026-08-18", "2026-11-17")]
    [InlineData(PeriodKind.Last12Months, "2025-11-18", "2026-11-17")]
    public void Periods_cover_the_expected_production_days(PeriodKind kind, string first, string last)
    {
        var p = new Period(kind, default, default);
        Assert.Equal((DateTime.Parse(first), DateTime.Parse(last)), p.Days(Noon));
        var (from, to) = p.Range(Noon);
        Assert.Equal(6, from.Hour);
        Assert.Equal(6, to.Hour);
        Assert.True(to > from);
    }

    [Fact]
    public void A_custom_period_given_backwards_is_one_day_not_an_empty_or_negative_range()
    {
        var p = new Period(PeriodKind.Custom, new DateTime(2026, 11, 10), new DateTime(2026, 11, 5));
        Assert.Equal((new DateTime(2026, 11, 10), new DateTime(2026, 11, 10)), p.Days(Noon));
        var (from, to) = p.Range(Noon);
        Assert.Equal(TimeSpan.FromDays(1), to - from);
        Assert.False(p.IncludesNow(Noon));
    }

    [Fact]
    public void The_month_on_its_first_day_before_6_is_the_previous_month()
    {
        var early = new DateTime(2026, 12, 1, 3, 0, 0);
        var p = new Period(PeriodKind.Month, default, default);
        Assert.Equal((new DateTime(2026, 11, 1), new DateTime(2026, 11, 30)), p.Days(early));
        Assert.Equal("novembre 2026", p.Label(early));
    }

    [Fact]
    public void Period_labels_are_french()
    {
        Assert.Equal("Aujourd'hui", Period.KindLabel(PeriodKind.Today));
        Assert.Equal("Dates", Period.KindLabel(PeriodKind.Custom));
        Assert.StartsWith("Hier, lundi 16 novembre 2026", new Period(PeriodKind.Yesterday, default, default).Label(Noon));
        Assert.Equal("du 11 nov. au 17 nov. 2026", new Period(PeriodKind.Last7Days, default, default).Label(Noon));
    }

    // ---------- formats ----------

    private static string N(string s) => s.Replace(' ', ' ').Replace(' ', ' ');

    [Theory]
    [InlineData(null, "N/D")]
    [InlineData(78.44, "78,4 %")]
    [InlineData(0.0, "0,0 %")]
    [InlineData(1234.5, "1 234,5 %")]
    public void Percentages_are_french(double? value, string expected)
    {
        Assert.Equal(expected, N(Fmt.Pct(value)));
    }

    [Fact]
    public void Signed_values_show_plus_only_above_zero()
    {
        Assert.Equal("+3,4 g", N(Fmt.SignedGrams(3.4)));
        Assert.Equal("-3,4 g", N(Fmt.SignedGrams(-3.4)));
        Assert.Equal("0,0 g", N(Fmt.SignedGrams(0)));
        Assert.Equal("+1,25 %", N(Fmt.SignedPct(1.25)));
        Assert.Equal("N/D", Fmt.SignedPct(null));
        Assert.Equal("1 003,4 g", N(Fmt.Grams(1003.4)));
    }

    [Fact]
    public void Masses_switch_to_tonnes_from_1000_kg()
    {
        Assert.Equal("12,5 kg", N(Fmt.Mass(12.5)));
        Assert.Equal("999 kg", N(Fmt.Mass(999)));
        Assert.Equal("1 000 kg", N(Fmt.Mass(1000)));
        Assert.Equal("12,4 t", N(Fmt.Mass(12_400)));
        Assert.Equal("surpoids 2,0 kg", N(Fmt.Giveaway(2)));
        Assert.Equal("sous-poids 2,0 kg", N(Fmt.Giveaway(-2)));
    }

    [Fact]
    public void Durations_and_ages_read_naturally()
    {
        var now = new DateTime(2026, 11, 17, 12, 0, 0);
        Assert.Equal("moins d'une minute", Fmt.Since(now.AddSeconds(-30), now));
        Assert.Equal("12 min", Fmt.Since(now.AddMinutes(-12), now));
        Assert.Equal("1 h 05", Fmt.Since(now.AddMinutes(-65), now));
        Assert.Equal("2 j 3 h", Fmt.Since(now.AddHours(-51), now));
        Assert.Equal("jamais", Fmt.Ago(null, now));
        Assert.Equal("à l'instant", Fmt.Ago(now.AddSeconds(-5), now));
        Assert.Equal("il y a 5 min", Fmt.Ago(now.AddMinutes(-5), now));
        Assert.Equal("aujourd'hui 08:30", Fmt.Ago(new DateTime(2026, 11, 17, 8, 30, 0), now));
        Assert.Equal("hier 08:30", Fmt.Ago(new DateTime(2026, 11, 16, 8, 30, 0), now));
        Assert.Equal("15/11/2026 08:30", Fmt.Ago(new DateTime(2026, 11, 15, 8, 30, 0), now));
        Assert.Equal("—", Fmt.Date(null));
    }

    [Theory]
    [InlineData(0, "0 arrêt")]
    [InlineData(1, "1 arrêt")]
    [InlineData(2, "2 arrêts")]
    public void Plural_agrees(long n, string expected)
    {
        Assert.Equal(expected, Plural.Of(n, "arrêt"));
    }
}
