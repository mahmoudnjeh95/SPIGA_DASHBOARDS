using Spiga.Core.Security;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.UI.Services;

// Production > Tableau de bord > Historique (kiosk: HistoryViewModel): the
// production hour by hour over chosen dates and filters, its totals, and the
// Excel / PDF report (ExportService, the kiosk's). Read through repositories
// limited to the account's machines; a team-bound account counts its team only.
public sealed class ProductionHistoryService(
    IDbConnectionFactory production, AppDbOptions appDb, AppSettings settings, TeamScheduleService teams, TimeProvider clock)
{
    // A year of hours over ten lines is ~90 000 rows: the screen keeps the
    // newest; the exports have them all.
    public const int MaxDays = 366;

    // Nothing older is read, whatever the dates asked.
    public DateTime DataSince => settings.DataStartDate;

    public IReadOnlyList<string> Teams => teams.TeamNames;

    public IReadOnlyList<double> Weights
        => settings.NominalRates.Where(r => r.WeightGrams > 0).Select(r => r.WeightGrams).Distinct().Order().ToList();

    public static bool CanExport(Actor actor) => NativePages.ExportPermission(NativePage.Dashboard) is { } export
                                                 && actor.Covers(export, DashboardDeckService.Permission);

    public async Task<List<Machine>> MachinesAsync(Actor actor)
        => (await Repository(actor).GetMachinesAsync())
            .Where(m => !settings.HiddenMachineIds.Contains(m.MachineId))
            .OrderBy(m => Array.IndexOf(SlideDeck.SectorOrder, m.Sector)).ThenBy(m => m.MachineId)
            .ToList();

    // from / to: production days (06:00 to 06:00, as on every other screen),
    // to included.
    public async Task<ProductionReport> SearchAsync(Actor actor, DateTime fromDay, DateTime toDay, DashboardFilter filter, CancellationToken cancel = default)
    {
        filter = DashboardDeckService.ForActor(actor, filter);
        if (toDay < fromDay)
            (fromDay, toDay) = (toDay, fromDay);
        var (from, to) = Period.RangeOf(fromDay, toDay);
        if ((to - from).TotalDays > MaxDays)
            throw new RuleViolationException($"Choisissez au plus {MaxDays} jours.");
        if (from < settings.DataStartDate && to > settings.DataStartDate)
            from = settings.DataStartDate.Date;

        var repository = Repository(actor);
        var machines = (await MachinesAsync(actor)).Where(filter.IncludesMachine).ToList();
        var lots = filter.Apply(await repository.GetLotsForMachinesAsync(machines.Select(m => m.MachineId).ToList(), from, to), teams);
        cancel.ThrowIfCancellationRequested();

        var names = machines.ToDictionary(m => m.MachineId, m => m.MachineName);
        var sectors = machines.ToDictionary(m => m.MachineId, m => m.Sector);
        var rows = lots
            .Where(l => l.IsProducing)
            .OrderByDescending(l => l.StartTime)
            .ThenBy(l => l.MachineId)
            .Select(l =>
            {
                var k = KpiCalculator.Summarize(new[] { l }, KpiCalculator.AvailabilityPercent(new[] { l }));
                return new HistoryRow
                {
                    StartTime = l.StartTime,
                    MachineId = l.MachineId,
                    MachineName = names.GetValueOrDefault(l.MachineId, l.MachineId),
                    Sector = sectors.GetValueOrDefault(l.MachineId, ""),
                    ShiftName = KpiCalculator.ShiftName(l.ShiftId),
                    Team = teams.TeamOf(l),
                    ProductName = l.ProductName ?? "",
                    TargetNetWeight = l.TargetNetWeight,
                    TareGrams = settings.FindTare(l.MachineId, l.TargetNetWeight),
                    AvgWeight = l.AvgWeight is { } a ? Math.Round(a, 1) : null,
                    DeviationGrams = k.WeightDeviationGrams,
                    ProductionKg = Math.Round(l.ProductionKg, 1),
                    TotalBags = l.TotalBags,
                    BagsInTolerance = l.BagsInTolerance,
                    BagsOverTolerance = l.BagsOverTolerance,
                    BagsUnderTolerance = l.BagsUnderTolerance,
                    SpeedBagsPerMinute = k.SpeedBagsPerMinute ?? 0,
                    MaxSpeedBagsPerMinute = k.MaxSpeedBagsPerMinute,
                    AvailabilityPercent = k.AvailabilityPercent,
                    TrsPercent = k.TrsPercent,
                    IsConform = l.IsConform,
                };
            })
            .ToList();
        var stops = await StopsAsync(actor, names.Keys.ToHashSet(), from, to, filter);
        return ProductionReport.Build(lots, machines, rows, teams, settings, from, to, filter.Describe(), PeriodRanges.DayStartHour, stops);
    }

    // Time lost by cause, for the report (same rules as Statistiques des
    // arrêts). Only for an account that may export the stops of all the
    // report shows; null otherwise, and with a weight chosen (a stop has none).
    private async Task<List<StopCauseRow>?> StopsAsync(Actor actor, HashSet<string> machines, DateTime from, DateTime to, DashboardFilter filter)
    {
        if (filter.TargetWeight != null || !MaintenanceExport.Allowed(actor, NativePage.StopStatistics)
            || !actor.Covers(StopStatsService.Permission, DashboardDeckService.Permission))
            return null;
        try
        {
            var planning = ScopedData.For(actor, StopStatsService.Permission, production, appDb, settings).Planning;
            var breaks = BreakSchedule.DayWindows(settings.PlannedBreaks);
            return (await planning.GetQualificationsAsync(from, to))
                .Where(q => q.StopStart >= from && q.StopStart < to && machines.Contains(q.MachineId)
                            && (filter.ShiftId == null || q.ShiftId == filter.ShiftId) && (filter.Team == null || q.Team == filter.Team)
                            && StopRules.Sees(actor, StopStatsService.Permission, q.Team))
                .GroupBy(q => StopCauses.Label(q.CauseCode))
                .Select(g => new StopCauseRow(g.Key, g.Sum(q => StopRules.NetMinutes(q, breaks)), g.Count()))
                .OrderByDescending(c => c.Minutes)
                .ToList();
        }
        catch (Exception ex)
        {
            // The production is what the page is for: it shows without them.
            AppLogger.Log("Historique : causes d'arrêt illisibles : " + ex.Message);
            return null;
        }
    }

    // The same machines and filters over the period of the same length just
    // before (cut at the same moment while the period is in progress). Null
    // when the data does not go back that far, or over more than a quarter.
    public async Task<(KpiSummary Kpis, string Text)?> BeforeAsync(Actor actor, DateTime firstDay, DateTime lastDay, DashboardFilter filter)
    {
        filter = DashboardDeckService.ForActor(actor, filter);
        var days = (lastDay.Date - firstDay.Date).Days + 1;
        var (from, to) = Period.RangeOf(firstDay.AddDays(-days), firstDay.AddDays(-1));
        if (days > 93 || from < settings.DataStartDate)
            return null;
        var now = clock.GetLocalNow().DateTime;
        if (now.AddDays(-days) < to)
            to = now.AddDays(-days);
        if (to <= from)
            return null;
        var machines = (await MachinesAsync(actor)).Where(filter.IncludesMachine).Select(m => m.MachineId).ToList();
        var lots = filter.Apply(await Repository(actor).GetLotsForMachinesAsync(machines, from, to), teams);
        if (lots.Count == 0)
            return null;
        var last = PeriodRanges.ProductionDay(to.AddTicks(-1));
        return (KpiCalculator.Summarize(lots, KpiCalculator.AvailabilityPercent(lots)),
            last == from.Date ? $"{from:dd/MM/yyyy}" : $"du {from:dd/MM/yyyy} au {last:dd/MM/yyyy}");
    }

    // The report file, for an account with the export right only.
    public static (string Name, string Mime, byte[] Bytes) Export(Actor actor, ProductionReport report, bool pdf,
        IProgress<int>? progress = null)
    {
        if (!CanExport(actor))
            throw new AccessDeniedException("Votre compte ne peut pas exporter le tableau de bord.");
        if (report.Detail.Count == 0)
            throw new RuleViolationException("Aucun résultat à exporter : lancez d'abord une recherche.");
        var name = $"rapport_production_{report.From:yyyyMMdd}_{report.To.AddDays(-1):yyyyMMdd}";
        return pdf
            ? (name + ".pdf", "application/pdf", ExportService.PdfBytes(report, progress))
            : (name + ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ExportService.ExcelBytes(report, progress));
    }

    private ProductionRepository Repository(Actor actor) => ScopedData.For(actor, DashboardDeckService.Permission, production, appDb, settings).Production;
}
