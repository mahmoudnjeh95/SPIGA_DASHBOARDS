using SpigaDashboards.App.Models;
using SpigaDashboards.App.ViewModels;

namespace SpigaDashboards.App.Services;

public sealed record MachineReportRow(string MachineId, string MachineName, string Sector, double TrsTarget, KpiSummary Kpis);

public sealed record WeightReportRow(string MachineId, string MachineName, WeightKpi Weight, double TareGrams, double NominalRate);

public sealed record GroupReportRow(string Label, KpiSummary Kpis);

// Time lost to one cause over the period: the stops given that cause.
public sealed record StopCauseRow(string Label, double Minutes, int Count);

// Everything an export shows (history browser -> Excel / PDF): the period
// and filters, the totals, the breakdowns per machine / weight / team / time
// step, and the hour-by-hour detail. Built once, rendered by ExportService.
public sealed class ProductionReport
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string FilterLabel { get; init; } = "";
    public DateTime GeneratedAt { get; init; } = DateTime.Now;
    public KpiSummary Summary { get; init; } = new();

    // Average of the machines' TRS targets (they can differ per machine).
    // Null without any machine.
    public double? TrsTarget { get; init; }
    public IReadOnlyList<MachineReportRow> Machines { get; init; } = Array.Empty<MachineReportRow>();
    public IReadOnlyList<WeightReportRow> Weights { get; init; } = Array.Empty<WeightReportRow>();
    public IReadOnlyList<GroupReportRow> Teams { get; init; } = Array.Empty<GroupReportRow>();
    public TimeGrain Grain { get; init; }
    public IReadOnlyList<GroupReportRow> Steps { get; init; } = Array.Empty<GroupReportRow>();
    // The trend charts: as the table, but hour by hour for a single day.
    public TimeGrain ChartGrain { get; init; }
    public IReadOnlyList<DashboardCharts.Step> ChartSteps { get; init; } = Array.Empty<DashboardCharts.Step>();
    // Longest first. Null: not part of this report (the account may not export
    // the stops, or a weight is chosen: a stop has none).
    public IReadOnlyList<StopCauseRow>? Stops { get; init; }
    public IReadOnlyList<HistoryRow> Detail { get; init; } = Array.Empty<HistoryRow>();

    // Hour a day of the report starts at: 0 = calendar days (WPF history),
    // 6 = production days (web Historique), said next to the period.
    public int DayStartHour { get; init; }
    public string DayRule => DayStartHour == 0 ? "" : $"journées de production, de {DayStartHour:00} h à {DayStartHour:00} h";

    // Nothing was read at all (dates to come, before the data): its
    // disponibilité is unknown, not 0 %.
    public bool HasData { get; init; } = true;

    public string PeriodText => $"du {From:dd/MM/yyyy} au {To.AddDays(-1):dd/MM/yyyy}";

    public static ProductionReport Build(
        IReadOnlyCollection<ProductionBucket> lots,
        IReadOnlyCollection<Machine> machines,
        IReadOnlyList<HistoryRow> detail,
        TeamScheduleService teams,
        AppSettings settings,
        DateTime from,
        DateTime to,
        string filterLabel,
        int dayStartHour = 0,
        IReadOnlyList<StopCauseRow>? stops = null)
    {
        var byMachine = lots.ToLookup(l => l.MachineId);
        var machineRows = machines
            .Where(m => byMachine[m.MachineId].Any())
            .Select(m =>
            {
                var machineLots = byMachine[m.MachineId].ToList();
                var band = settings.TrsBandFor(m.MachineId);
                return new MachineReportRow(m.MachineId, m.MachineName, m.Sector, band.Target,
                    KpiCalculator.Summarize(machineLots, KpiCalculator.AvailabilityPercent(machineLots), band,
                        settings.WeightBandFor(m.MachineId)));
            })
            .ToList();

        var weightRows = machineRows
            .SelectMany(m => m.Kpis.Weights.Select(w => new WeightReportRow(m.MachineId, m.MachineName, w,
                settings.FindTare(m.MachineId, w.TargetWeight), settings.FindNominalRate(m.MachineId, w.TargetWeight))))
            .ToList();

        var teamRows = lots.GroupBy(teams.TeamOf)
            .OrderBy(g => g.Key)
            .Select(g => new GroupReportRow(g.Key, KpiCalculator.Summarize(g.ToList(), KpiCalculator.AvailabilityPercent(g.ToList()))))
            .ToList();

        var grain = PeriodRanges.GrainFor(from, to);
        // A single day: its charts by hour (one bar says nothing), its table by day.
        var chartGrain = grain;
        if (grain == TimeGrain.Hour)
            grain = TimeGrain.Day;
        var groups = PeriodRanges.Group(lots, from, to, grain, DateTime.Now, dayStartHour);
        var chartGroups = chartGrain == grain ? groups : PeriodRanges.Group(lots, from, to, chartGrain, DateTime.Now, dayStartHour);
        // Twelve months can hold the same month of two years.
        if (chartGrain == TimeGrain.Month)
            chartGroups = chartGroups.Select(g => (g.Key, $"{g.Label} {g.Key:yy}", g.Lots)).ToList();
        var stepRows = groups
            .Select(g => new GroupReportRow(StepLabel(g.Key, grain), KpiCalculator.Summarize(g.Lots, KpiCalculator.AvailabilityPercent(g.Lots))))
            .ToList();

        // No production: the target of the machines searched, not a default one.
        var targetIds = machineRows.Count > 0 ? machineRows.Select(m => m.MachineId) : machines.Select(m => m.MachineId);
        var bands = targetIds.Select(settings.TrsBandFor).ToList();
        var trsBand = TrsBand.Average(bands);
        return new ProductionReport
        {
            From = from,
            To = to,
            DayStartHour = dayStartHour,
            HasData = lots.Count > 0,
            FilterLabel = filterLabel,
            Summary = KpiCalculator.Summarize(lots, KpiCalculator.AvailabilityPercent(lots), trsBand),
            TrsTarget = TrsBand.TargetOf(bands),
            Machines = machineRows,
            Weights = weightRows,
            Teams = teamRows,
            Grain = grain,
            Steps = stepRows,
            ChartGrain = chartGrain,
            ChartSteps = DashboardCharts.Steps(chartGroups),
            Stops = stops,
            Detail = detail,
        };
    }

    private static string StepLabel(DateTime key, TimeGrain grain) => grain switch
    {
        TimeGrain.Week => $"Semaine du {key:dd/MM/yyyy}",
        TimeGrain.Month => key.ToString("MM/yyyy"),
        _ => key.ToString("dd/MM/yyyy"),
    };
}
