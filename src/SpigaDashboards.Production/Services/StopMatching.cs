using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Services;

// The detected stops of the Arrêts page (WPF and Razor) with the causes
// given in Qualification des arrêts.
public static class StopMatching
{
    // A cause belongs to a stop of the same machine that starts within this
    // many minutes of it (the start read again can move by a reading).
    public const double ToleranceMinutes = 3;

    // Each stop with its cause, each cause used once: the closest pairs first.
    // Two causes can start within 3 min of one stop (the end of a poste and
    // the start of the next): the first in the list would take the cause of
    // the stop beside it.
    public static Dictionary<ProductionStop, StopQualification> Nearest(IReadOnlyList<ProductionStop> stops, IReadOnlyList<StopQualification> quals)
    {
        var byMachine = quals.ToLookup(q => q.MachineId);
        var pairs = stops
            .SelectMany(s => byMachine[s.MachineId].Select(q => (Stop: s, Cause: q, Gap: Math.Abs((q.StopStart - s.Start).TotalMinutes))))
            .Where(p => p.Gap <= ToleranceMinutes)
            .OrderBy(p => p.Gap).ThenBy(p => p.Stop.Start).ThenBy(p => p.Cause.Id);
        var used = new HashSet<StopQualification>(ReferenceEqualityComparer.Instance);
        var matched = new Dictionary<ProductionStop, StopQualification>(ReferenceEqualityComparer.Instance);
        foreach (var (stop, cause, _) in pairs)
            if (!matched.ContainsKey(stop) && !used.Contains(cause))
            {
                matched[stop] = cause;
                used.Add(cause);
            }
        return matched;
    }

    // Each detected stop gets its cause, matched as in the qualification page
    // (Nearest: same machine, start within 3 min, each cause used once). Causes left
    // over (pannes declared by hand) are listed as stops of their own when
    // they start in [from, to) (read the causes 1 h wider for the matching).
    public static List<ProductionStop> WithQualifications(List<ProductionStop> stops, IReadOnlyList<StopQualification> quals,
        IReadOnlyDictionary<string, string> names, DateTime from, DateTime to)
    {
        var matched = Nearest(stops, quals);
        var used = matched.Values.Select(q => q.Id).ToHashSet();
        foreach (var stop in stops)
            stop.Qualification = matched.GetValueOrDefault(stop);
        // A long stop qualified on one of its postes: the others show the
        // same cause (the qualification page saves it for each of them).
        foreach (var stop in stops.Where(s => s.Qualification == null))
            stop.Qualification = stops.FirstOrDefault(o => o.Qualification != null && o.MachineId == stop.MachineId
                && o.RunStart == stop.RunStart)?.Qualification;

        var extra = quals.Where(q => !used.Contains(q.Id) && q.StopStart >= from && q.StopStart < to && q.StopEnd > q.StopStart)
            .Select(q => new ProductionStop
            {
                MachineId = q.MachineId,
                MachineName = names.GetValueOrDefault(q.MachineId, q.MachineId),
                ShiftDate = q.ShiftDate,
                ShiftId = q.ShiftId,
                Team = q.Team,
                Start = q.StopStart,
                End = q.StopEnd,
                RunStart = q.StopStart,
                Qualification = q,
            });
        return stops.Concat(extra)
            .OrderBy(s => s.ShiftDate).ThenBy(s => s.ShiftId).ThenBy(s => s.MachineId).ThenBy(s => s.Start)
            .ToList();
    }

    // The postes of these days: Matin of the first (06:00) to Nuit of the
    // last (06:00 the morning after); the two days in either order.
    public static (DateTime From, DateTime To) PostesOf(DateTime firstDay, DateTime lastDay)
    {
        var (a, b) = firstDay.Date <= lastDay.Date ? (firstDay.Date, lastDay.Date) : (lastDay.Date, firstDay.Date);
        return (a.AddHours(6), b.AddDays(1).AddHours(6));
    }
}

// Stops of one team over a search: count, total time, and the part that
// is real machine stops (not "Sans données").
public sealed record TeamStopTotal(string Team, int Count, double TotalMinutes, double StopMinutes)
{
    public string TotalText => ProductionStop.FormatDuration(TotalMinutes);
    public string StopText => ProductionStop.FormatDuration(StopMinutes);

    public static List<TeamStopTotal> Of(IEnumerable<ProductionStop> stops)
        => stops.GroupBy(s => s.Team).OrderBy(g => g.Key)
            .Select(g => new TeamStopTotal(g.Key, g.Count(), g.Sum(s => s.NetMinutes), g.Where(s => !s.IsMostlyNoData).Sum(s => s.NetMinutes)))
            .ToList();
}
