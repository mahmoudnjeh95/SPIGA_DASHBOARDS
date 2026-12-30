using System.Globalization;
using Spiga.Core.Security;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// Maintenance > Statistiques des arrêts (web and desktop): the qualified
// stops of today / the last 7, 30 or 90 days, by cause, component, line,
// day and hour, poste and team, plus the components that keep failing.
// Only stops given a cause count (Qualification des arrêts). Same figures
// as the former WPF tab (StatsViewModel), read through repositories limited
// to the account's machines for the page's right. Period, length of a stop,
// MTBF and MTTR: StopRules, the same as on Arrêts and Qualification.
public sealed class StopStatsService(
    IDbConnectionFactory production, AppDbOptions appDb, AppSettings settings, TeamScheduleService teams, TimeProvider clock)
{
    public static readonly string Permission = NativePages.Permission(NativePage.StopStatistics);

    public static readonly int[] Periods = { 1, 7, 30, 90 };

    private DateTime Now => clock.GetLocalNow().DateTime;

    // The account's lines for this page: active, not hidden, couscous first.
    public async Task<List<Machine>> MachinesAsync(Actor actor)
    {
        var (repository, _) = Repositories(actor);
        return (await repository.GetMachinesAsync())
            .Where(m => m.IsActive && !settings.HiddenMachineIds.Contains(m.MachineId))
            .OrderBy(m => SectorOrder(m.Sector)).ThenBy(m => m.MachineId)
            .ToList();
    }

    public IReadOnlyList<string> Teams => teams.TeamNames;

    // A team-limited account sees its team's stops only.
    public static string? TeamFor(Actor actor, string? chosen) => actor.Team ?? chosen;

    public (DateTime From, DateTime PrevFrom) Range(int days)
    {
        var (from, _) = StopRules.Range(days, Now);
        return (from, from.AddDays(-days));
    }

    public async Task<StopStats> LoadAsync(Actor actor, StatsFilter filter)
    {
        actor.Demand(Permission);
        var now = Now;
        var today = filter.PeriodDays == 1;
        var (from, prevFrom) = Range(filter.PeriodDays);
        var (productionRepo, planning) = Repositories(actor);
        var all = await MachinesAsync(actor);
        var machines = filter.MachineId == null ? all : all.Where(m => m.MachineId == filter.MachineId).ToList();
        var ids = machines.Select(m => m.MachineId).ToHashSet();
        var team = TeamFor(actor, filter.Team);
        bool Keep(StopQualification q) => ids.Contains(q.MachineId) && (!filter.PannesOnly || q.IsPanne) && (team == null || q.Team == team)
            && StopRules.Sees(actor, Permission, q.Team);
        var breaks = BreakSchedule.DayWindows(settings.PlannedBreaks);
        double Net(StopQualification q) => StopRules.NetMinutes(q, breaks);

        var quals = (await planning.GetQualificationsAsync(prevFrom, now.AddDays(1))).Where(Keep).ToList();
        var cur = quals.Where(q => q.StopStart >= from).ToList();
        var prev = quals.Where(q => q.StopStart < from).ToList();

        var minutes = cur.Sum(Net);
        var prevMinutes = prev.Sum(Net);
        // MTBF and MTTR are about the pannes only, whatever the box « pannes seulement ».
        var failures = StopRules.FailureCount(cur);
        var prevFailures = StopRules.FailureCount(prev);
        var repair = failures == 0 ? 0 : cur.Where(q => q.IsPanne).Sum(Net) / failures;
        var prevRepair = prevFailures == 0 ? 0 : prev.Where(q => q.IsPanne).Sum(Net) / prevFailures;
        var stats = new StopStats { From = from, To = now, Minutes = minutes, Count = cur.Count, Failures = failures };
        stats.Tiles.Add(new StatTile(filter.PannesOnly ? "Pannes" : "Arrêts qualifiés", cur.Count.ToString(CultureInfo.InvariantCulture),
            today ? $"vs {prev.Count} hier" : $"vs {prev.Count} sur les {filter.PeriodDays} j précédents", Delta(cur.Count, prev.Count), DeltaCss(cur.Count, prev.Count)));
        stats.Tiles.Add(new StatTile("Temps d'arrêt", Duration(minutes), $"vs {Duration(prevMinutes)} avant",
            Delta(minutes, prevMinutes), DeltaCss(minutes, prevMinutes)));
        // MTBF and lost availability need the lines' run hours: AddRunHoursAsync.
        stats.Tiles.Add(new StatTile("MTBF · temps moyen entre pannes", "…", "calcul du temps de marche…"));
        stats.Tiles.Add(new StatTile("MTTR · temps moyen de réparation", failures == 0 ? "—" : Duration(repair),
            Failures(failures) + (prevFailures == 0 ? "" : $" · vs {Duration(prevRepair)} avant"),
            failures == 0 ? "" : Delta(repair, prevRepair), failures == 0 ? null : DeltaCss(repair, prevRepair)));
        stats.Tiles.Add(new StatTile("Disponibilité perdue", "…", "du temps de marche + arrêts"));

        // Pareto by cause and by component
        stats.ByCause = Pareto(cur.GroupBy(q => StopCauses.Label(q.CauseCode)), Net, minutes, 8);
        // The components among the stops that have one: the share and the
        // cumulated line end at 100 %, a change of format is not a component.
        var withComponent = cur.Where(q => !string.IsNullOrWhiteSpace(q.Component)).ToList();
        var componentMinutes = withComponent.Sum(Net);
        var components = withComponent.GroupBy(q => q.Component!.Trim(), StringComparer.OrdinalIgnoreCase).ToList();
        stats.ByComponent = Pareto(components, Net, componentMinutes, 8);
        var top = components.Select(g => (g.Key, Minutes: g.Sum(Net))).OrderByDescending(x => x.Minutes).Take(3).ToList();
        stats.ParetoCaption = minutes <= 0 ? "Aucun arrêt qualifié sur la période"
            : componentMinutes <= 0 ? "Aucun composant indiqué sur la période"
            : (top.Count == 1 ? $"{top[0].Key} représente" : $"{string.Join(", ", top.Select(x => x.Key))} représentent")
              + $" {top.Sum(x => x.Minutes) / componentMinutes * 100:0} % du temps des arrêts qui ont un composant "
              + $"({componentMinutes / minutes * 100:0} % du temps d'arrêt qualifié)";

        // By line
        var perMachine = machines.Select(m => (m, list: cur.Where(q => q.MachineId == m.MachineId).ToList()))
            .OrderByDescending(x => x.list.Sum(Net)).ToList();
        stats.ByMachine = perMachine.Select(x =>
        {
            var mins = x.list.Sum(Net);
            return new StatGroup(x.m.MachineName, mins, x.list.Count,
                Tooltip: $"{x.m.MachineName} : {Duration(mins)} · {Stops(x.list.Count)}" + (StopRules.FailureCount(x.list) is var n and > 0 ? $" · {Failures(n)}, MTTR {Duration(x.list.Where(q => q.IsPanne).Sum(Net) / n)}" : ""));
        }).ToList();
        var top2 = perMachine.Take(2).Sum(x => x.list.Sum(Net));
        stats.MachineCaption = minutes <= 0 || perMachine.Count < 2 ? ""
            : $"{perMachine[0].m.MachineName} et {perMachine[1].m.MachineName} : {top2 / minutes * 100:0} % du temps perdu";

        // Day of week x hour of the start
        foreach (var q in cur)
        {
            var d = ((int)q.StopStart.DayOfWeek + 6) % 7;
            stats.HeatMax = Math.Max(stats.HeatMax, ++stats.Heat[d, q.StopStart.Hour]);
        }
        var peak = Enumerable.Range(0, 24).Select(h => (h, n: Enumerable.Range(0, 7).Sum(d => stats.Heat[d, h]))).OrderByDescending(x => x.n).First();
        stats.HeatCaption = cur.Count == 0 ? "Heure de début de chaque arrêt"
            : $"Heure de début de chaque arrêt · heure la plus chargée : {peak.h:00}h ({Stops(peak.n)})";

        // By poste and team
        stats.ByPoste = Groups(cur.GroupBy(q => KpiCalculator.ShiftName(q.ShiftId)), Net, new[] { "Matin", "Après-midi", "Nuit" });
        stats.ByTeam = Groups(cur.GroupBy(q => q.Team), Net, team == null ? teams.TeamNames.ToArray() : new[] { team });
        var night = cur.Where(q => q.ShiftId == 3).Sum(Net);
        stats.GroupCaption = minutes <= 0 ? "" : $"Le poste de nuit concentre {night / minutes * 100:0} % du temps d'arrêt";

        // 12-week trend (whatever the period)
        // Weeks of production days: Monday 06:00 to Monday 06:00.
        var day = Spiga.Core.Plant.Shifts.ProductionDate(now);
        var weekStart = day.AddDays(-(((int)day.DayOfWeek + 6) % 7)).AddHours(Period.DayStartHour);
        var trend = (await planning.GetQualificationsAsync(weekStart.AddDays(-77), now.AddDays(1))).Where(Keep).ToList();
        stats.Weeks = Enumerable.Range(0, 12).Select(i =>
        {
            var ws = weekStart.AddDays(-7 * (11 - i));
            var inWeek = trend.Where(q => q.StopStart >= ws && q.StopStart < ws.AddDays(7)).ToList();
            var week = ISOWeek.GetWeekOfYear(ws);
            var mins = inWeek.Sum(Net);
            return new StatGroup("S" + week, mins, inWeek.Count,
                Tooltip: $"Semaine {week} : {Duration(mins)}" + (ws == weekStart ? " (en cours)" : ""));
        }).ToList();

        // Components that keep failing on the same line
        var plans = await planning.GetPlansAsync();
        var names = all.ToDictionary(m => m.MachineId, m => m.MachineName);
        foreach (var g in cur.Where(q => q.IsPanne && !string.IsNullOrEmpty(q.Component))
                     .GroupBy(q => (q.MachineId, Component: q.Component!.ToLowerInvariant()))
                     .Where(g => g.Count() >= 3).OrderByDescending(g => g.Count()))
        {
            var component = g.First().Component!;
            var plan = plans.FirstOrDefault(p => p.MachineId == g.Key.MachineId && p.Task.Contains(component, StringComparison.OrdinalIgnoreCase));
            stats.Repeats.Add(new RepeatFailure(g.Key.MachineId, names.GetValueOrDefault(g.Key.MachineId, g.Key.MachineId), component, g.Count(),
                Duration(g.Sum(Net)),
                today ? $"{((now - from).TotalHours / g.Count()).ToString("0.#", Fmt.French)} h" : $"{((double)filter.PeriodDays / g.Count()).ToString("0.#", Fmt.French)} j",
                plan == null ? null : Rule(plan)));
        }
        return stats;
    }

    public const string ProductionDown = "Base de production injoignable : le MTBF, la disponibilité perdue et les arrêts sans cause ne sont pas calculés.";

    // MTBF and lost availability: the run hours of the lines (production
    // database, the slow part), read after the rest is shown. Not readable
    // (base slow or down): "—".
    public async Task AddRunHoursAsync(Actor actor, StatsFilter filter, StopStats stats)
    {
        var (productionRepo, _) = Repositories(actor);
        var all = await MachinesAsync(actor);
        var ids = (filter.MachineId == null ? all : all.Where(m => m.MachineId == filter.MachineId)).Select(m => m.MachineId).ToList();
        var team = TeamFor(actor, filter.Team);
        double runHours = 0;
        try
        {
            runHours = (await RunBucketsAsync(productionRepo, ids, stats.From, stats.To, byHour: team != null || IsLimited(actor)))
                .Where(b => team == null || teams.TeamOf(b) == team)
                .Where(b => !IsLimited(actor) || StopRules.Sees(actor, Permission, teams.TeamOf(b)))
                .Sum(b => b.RunMinutes) / 60;
        }
        catch (Exception ex)
        {
            AppLogger.Log("Statistiques des arrêts : temps de marche non lu : " + ex.Message);
            stats.ProductionError = ProductionDown;
        }
        var minutes = stats.Minutes;
        stats.Tiles[2] = new StatTile("MTBF · temps moyen entre pannes", stats.Failures == 0 || runHours <= 0 ? "—" : $"{(runHours / stats.Failures).ToString("N0", Fmt.French)} h",
            runHours <= 0 ? "temps de marche inconnu" : $"{Failures(stats.Failures)} · {runHours.ToString("N0", Fmt.French)} h de marche des lignes");
        stats.Tiles[4] = new StatTile("Disponibilité perdue",
            runHours <= 0 ? "—" : (minutes / 60 / (runHours + minutes / 60) * 100).ToString("0.0", Fmt.French) + " %",
            "du temps de marche + arrêts");
    }

    // A role of the account is limited to a team: the figures are its teams' only.
    private bool IsLimited(Actor actor) => teams.TeamNames.Any(t => !StopRules.Sees(actor, Permission, t));

    // Production from `from` (06:00) to now. Day buckets are light but start
    // at midnight: the first morning is read by the hour. One team needs
    // hours all along (a day mixes the three postes).
    private static async Task<List<ProductionBucket>> RunBucketsAsync(ProductionRepository repository, List<string> ids, DateTime from, DateTime to, bool byHour)
    {
        if (ids.Count == 0)
            return new();
        var midnight = from.Date.AddDays(1);
        if (byHour || to <= midnight)
            return await repository.GetLotsForMachinesAsync(ids, from, to, BucketSize.Hour);
        var first = await repository.GetLotsForMachinesAsync(ids, from, midnight, BucketSize.Hour);
        return first.Concat(await repository.GetLotsForMachinesAsync(ids, midnight, to, BucketSize.Day)).ToList();
    }

    // Stops of the period still without a cause, as the qualification page
    // would count them once opened (a stop following one already qualified,
    // or covered by a planned slot, gets its cause there): the statistics
    // leave them out. Followed: causes given during a stop, that now go to
    // its end and to the postes it ran into; what LoadAsync gave is to be
    // read again.
    public async Task<(int Count, double Minutes, int Followed)> UnqualifiedAsync(Actor actor, StatsFilter filter)
    {
        var now = Now;
        var (from, _) = Range(filter.PeriodDays);
        var (productionRepo, planning) = Repositories(actor);
        var all = await MachinesAsync(actor);
        var machines = filter.MachineId == null ? all : all.Where(m => m.MachineId == filter.MachineId).ToList();
        if (machines.Count == 0)
            return (0, 0, 0);
        var team = TeamFor(actor, filter.Team);
        var names = machines.ToDictionary(m => m.MachineId, m => m.MachineName);
        var segments = await productionRepo.GetLineSegmentsAsync(names.Keys.ToList(), from, now);
        var stops = StopDetector.Detect(segments, from, now, settings, teams, names);
        var quals = (await planning.GetQualificationsAsync(from.AddDays(-1), now.AddHours(1))).Where(q => names.ContainsKey(q.MachineId)).ToList();
        var slots = await planning.GetEventsAsync(from, now);
        var refused = await planning.GetRefusalsAsync(from, now);

        // Matched as the qualification page matches them.
        var matched = StopMatching.Nearest(stops, quals);

        bool HasCause(ProductionStop s)
        {
            if (matched.ContainsKey(s))
                return true;
            // The rest of a long stop qualified on an earlier poste.
            if (matched.Any(m => !m.Value.IsManual && m.Key.MachineId == s.MachineId && m.Key.RunStart == s.RunStart && m.Key.Start < s.Start))
                return true;
            // In a planned stop or maintenance slot.
            return StopRules.SlotOf(s.MachineId, s.Start, s.End, s.IsLive, slots, now, refused) != null;
        }

        var open = stops.Where(s => (team == null || s.Team == team) && StopRules.Sees(actor, Permission, s.Team) && !HasCause(s)).ToList();
        var followed = await StopQualificationService.FollowStopsAsync(planning, stops, matched, quals);
        return (open.Count, open.Sum(s => s.NetMinutes), followed);
    }

    private (ProductionRepository Production, PlanningRepository Planning) Repositories(Actor actor)
        => ScopedData.For(actor, Permission, production, appDb, settings);

    private static List<StatGroup> Pareto(IEnumerable<IGrouping<string, StopQualification>> groups, Func<StopQualification, double> net, double total, int take)
    {
        var list = groups.Select(g => (g.Key, mins: g.Sum(net), n: g.Count()))
            .OrderByDescending(x => x.mins).ToList();
        var cut = list.Count > take;
        if (cut)
        {
            var rest = list.Skip(take - 1).ToList();
            list = list.Take(take - 1).Append(("Autres", rest.Sum(x => x.mins), rest.Sum(x => x.n))).ToList();
        }
        double cum = 0;
        return list.Select((x, i) =>
        {
            cum += x.mins;
            return new StatGroup(x.Key, x.mins, x.n, total > 0 ? cum / total * 100 : 0,
                $"{x.Key} : {Duration(x.mins)} · {Stops(x.n)} · {(total > 0 ? x.mins / total * 100 : 0):0} % du total", cut && i == take - 1);
        }).ToList();
    }

    private static List<StatGroup> Groups(IEnumerable<IGrouping<string, StopQualification>> groups, Func<StopQualification, double> net, string[] order)
    {
        var map = groups.ToDictionary(g => g.Key, g => (mins: g.Sum(net), n: g.Count()));
        return order.Concat(map.Keys.Where(k => !order.Contains(k))).Select(k =>
        {
            var (mins, n) = map.GetValueOrDefault(k);
            return new StatGroup(k, mins, n, Tooltip: $"{k} : {Duration(mins)} · {Stops(n)}");
        }).ToList();
    }

    public static string Rule(MaintenancePlan p) => p.Kind == MaintenanceKind.Calendar
        ? $"Calendaire · tous les {p.IntervalDays} j"
        : $"Usage · tous les {p.IntervalBags.ToString("N0", Fmt.French)} sacs";

    // "7 min", "1 h 05", and from a day on "2 j", "1 j 6 h", "2 j 4 h 30"
    public static string Duration(double minutes)
    {
        var total = (int)Math.Round(minutes);
        if (total < 24 * 60)
            return ProductionStop.FormatDuration(total);
        var (days, hours, mins) = (total / 1440, total % 1440 / 60, total % 60);
        return $"{days} j" + (hours > 0 || mins > 0 ? $" {hours} h" : "") + (mins > 0 ? $" {mins:00}" : "");
    }

    // Short bar label: "45 min", "6,5 h", "25 h".
    public static string Hours(double hours) => hours <= 0 ? ""
        : hours < 1 ? $"{hours * 60:0} min"
        : hours.ToString(hours < 10 ? "0.#" : "0", Fmt.French) + " h";

    private static string Failures(int n) => n == 0 ? "aucune panne" : Spiga.Core.Plural.Of(n, "panne");

    private static string Stops(int n) => $"{n} arrêt{(n > 1 ? "s" : "")}";

    private static string Delta(double cur, double prev)
        => prev <= 0 ? "" : (cur >= prev ? "▲ " : "▼ ") + Math.Abs((cur - prev) / prev * 100).ToString("0", CultureInfo.InvariantCulture) + " %";

    // More stops is bad, fewer is good.
    private static string? DeltaCss(double cur, double prev) => prev <= 0 ? null : cur > prev ? "bad" : "ok";


    private static int SectorOrder(string sector) => sector switch
    {
        "Couscous" => 0,
        "Pate courte" => 1,
        "Pate longue" => 2,
        "Pate" => 3,
        _ => 4,
    };
}

public sealed record StatsFilter(int PeriodDays, string? MachineId, string? Team, bool PannesOnly);

public sealed record StatTile(string Label, string Value, string Hint, string Delta = "", string? DeltaCss = null);

// One bar of a chart: stop time, number of stops and, for a Pareto, the
// cumulated share of the total stop time (IsRest: « Autres », several of them).
public sealed record StatGroup(string Label, double Minutes, int Count, double? Cumul = null, string Tooltip = "", bool IsRest = false);

// The same component failing again and again on one line. PlanRule: its
// preventive maintenance rule, null = none.
public sealed record RepeatFailure(string MachineId, string MachineName, string Component, int Count, string Lost, string Every, string? PlanRule);

public sealed class StopStats
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }

    // Stop time and number of stops of the period.
    public double Minutes { get; init; }
    public int Count { get; init; }

    // Pannes of the period, one running over several postes counted once (StopRules.FailureCount).
    public int Failures { get; init; }
    public List<StatTile> Tiles { get; private set; } = new();
    public List<StatGroup> ByCause { get; set; } = new();
    public List<StatGroup> ByComponent { get; set; } = new();
    public List<StatGroup> ByMachine { get; set; } = new();
    public List<StatGroup> ByPoste { get; set; } = new();
    public List<StatGroup> ByTeam { get; set; } = new();
    public List<StatGroup> Weeks { get; set; } = new();
    public string ParetoCaption { get; set; } = "";
    // Production database down: said in plain words, as on the other pages.
    public string? ProductionError { get; set; }
    public string MachineCaption { get; set; } = "";
    public string GroupCaption { get; set; } = "";
    public string HeatCaption { get; set; } = "";

    // Stops started on each day of the week (Monday first) and hour.
    public int[,] Heat { get; } = new int[7, 24];
    public int HeatMax { get; set; }
    public List<RepeatFailure> Repeats { get; } = new();

    // MTBF and lost availability still being calculated (AddRunHoursAsync).
    public bool Pending => Tiles.Any(t => t.Value == "…");

    // What an export writes: a copy that the calculation going on does not
    // change, a figure not in yet said as such.
    public StopStats ForExport()
    {
        var copy = (StopStats)MemberwiseClone();
        copy.Tiles = Tiles.Select(t => t.Value == "…" ? t with { Value = "—", Hint = "pas encore calculé au moment de l'export" } : t).ToList();
        return copy;
    }
}
