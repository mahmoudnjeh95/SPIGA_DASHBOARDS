using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Services;

// Lines standing still right now, each from the start of its stop (same rules
// as the Arrêts window: StopDetector.StoppedRuns, Parametres threshold,
// planned breaks left out), with their qualification or calendar slot. Read
// once a minute at most and shared by every screen and account: always read
// for every machine, then limited to the machines of the caller's repository.
public static class OngoingStopService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(50);

    // First look back over a few hours; a stop already running at its start
    // is searched further back, for that line only.
    private static readonly TimeSpan[] Lookbacks = { TimeSpan.FromHours(3), TimeSpan.FromDays(3), TimeSpan.FromDays(15) };

    // GetLineSegmentsAsync reads snapshots from this long before `from`: a
    // stop starting that early may have started earlier still.
    private static readonly TimeSpan SnapshotMargin = TimeSpan.FromHours(6);

    // A stop is still going on while nothing came after it: its last snapshot
    // is recent, or older than this and GetLineSegmentsAsync has already
    // added the "no data" stretch up to now (StatsViewer silent over 10 min).
    // Shorter would drop every stopped line for a few minutes whenever
    // StatsViewer pauses, and bring them back as new stops (new pop-up).
    public static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(11);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _readAt = DateTime.MinValue;
    private static IReadOnlyDictionary<string, OngoingStop> _last = new Dictionary<string, OngoingStop>();

    // Start found by a deep look-back, kept while the line stays stopped so
    // the next reads only look back a few hours.
    private static readonly Dictionary<string, DateTime> KnownStarts = new();

    // Lines whose stop ended (in the previous read, not in this one), for the
    // "REPRISE" bar of their slides during RecoveryShown.
    public static readonly TimeSpan RecoveryShown = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, StopRecovery> Recoveries = new();

    // The stops of the machines this repository may see.
    public static async Task<IReadOnlyDictionary<string, OngoingStop>> GetAsync(ProductionRepository repository, AppSettings settings)
    {
        // Read through the caller's own repository, the shared list would lose
        // the other accounts' machines, and TrackRecoveries would announce
        // them as producing again.
        var stops = await GetAllAsync(repository.ForEveryMachine(), settings);
        var access = repository.Access;
        return access.IsRestricted
            ? stops.Where(s => access.Allows(s.Key, s.Value.Sector)).ToDictionary(s => s.Key, s => s.Value)
            : stops;
    }

    // The next GetAsync reads the databases again (tests).
    public static void ExpireCache() => _readAt = DateTime.MinValue;

    private static async Task<IReadOnlyDictionary<string, OngoingStop>> GetAllAsync(ProductionRepository repository, AppSettings settings)
    {
        await OffUiThread.Switch();
        await Gate.WaitAsync();
        try
        {
            if (DateTime.Now - _readAt < CacheFor)
                return _last;
            var fresh = await ReadAsync(repository, settings);
            TrackRecoveries(_last, fresh, DateTime.Now);
            _last = fresh;
            _readAt = DateTime.Now;
            return _last;
        }
        catch (Exception ex)
        {
            AppLogger.Log("Arrêts en cours illisibles : " + ex.Message);
            return _last;
        }
        finally
        {
            Gate.Release();
        }
    }

    // The line's stop that ended less than RecoveryShown ago, if any.
    public static StopRecovery? RecentRecovery(string machineId)
    {
        lock (Recoveries)
        {
            return Recoveries.TryGetValue(machineId, out var recovery) && DateTime.Now - recovery.At < RecoveryShown
                ? recovery : null;
        }
    }

    // Since when the line sends nothing, or null when what is known of this
    // stop is a line standing still: it is quiet now, and was for at least half
    // of the stop (the rule of the lists: ProductionStop.IsMostlyNoData). A
    // real stop followed by a short silence stays a stop. start: the stop's,
    // which may be earlier than the run read (the part before it is taken as
    // like its first segment).
    public static DateTime? SilentSince(IReadOnlyList<LineSegment> run, DateTime start)
    {
        if (run.Count == 0 || run[^1].State != LineState.NoData)
            return null;
        var first = run.Count - 1;
        while (first > 0 && run[first - 1].State == LineState.NoData)
            first--;
        var silent = run.Where(s => s.State == LineState.NoData).Sum(s => (s.EndTime - s.StartTime).TotalMinutes);
        if (run[0].State == LineState.NoData)
            silent += Math.Max(0, (run[0].StartTime - start).TotalMinutes);
        if (silent < (run[^1].EndTime - start).TotalMinutes / 2)
            return null;
        return first == 0 && start < run[0].StartTime ? start : run[first].StartTime;
    }

    private static void TrackRecoveries(IReadOnlyDictionary<string, OngoingStop> before,
        IReadOnlyDictionary<string, OngoingStop> now, DateTime at)
    {
        lock (Recoveries)
        {
            foreach (var (id, stop) in before)
            {
                // Data coming back is not a line producing again.
                if (!now.ContainsKey(id) && !stop.IsSilent)
                    Recoveries[id] = new StopRecovery(stop, at);
            }
            foreach (var id in now.Keys)
                Recoveries.Remove(id);
            foreach (var id in Recoveries.Where(r => at - r.Value.At >= RecoveryShown).Select(r => r.Key).ToList())
                Recoveries.Remove(id);
        }
    }

    private static async Task<IReadOnlyDictionary<string, OngoingStop>> ReadAsync(ProductionRepository repository, AppSettings settings)
    {
        var now = DateTime.Now;
        var machines = await repository.GetMachinesAsync();
        var byId = machines.ToDictionary(m => m.MachineId);
        var windows = BreakSchedule.DayWindows(settings.PlannedBreaks);
        var threshold = Math.Max(1, settings.StopThresholdMinutes);

        var starts = new Dictionary<string, (DateTime Start, DateTime? SilentSince)>();
        var pending = machines.Select(m => m.MachineId).ToList();
        foreach (var lookback in Lookbacks)
        {
            if (pending.Count == 0)
                break;
            var from = now - lookback;
            var segments = await repository.GetLineSegmentsAsync(pending, from, now.AddMinutes(1));
            var byLine = segments.ToLookup(s => s.MachineId);
            var deeper = new List<string>();
            foreach (var id in pending)
            {
                var line = byLine[id].OrderBy(s => s.StartTime).ToList();
                var run = StopDetector.StoppedRuns(line).LastOrDefault();
                // Over as soon as the restart is confirmed (MinRestartMinutes
                // of production after it), not LiveWindow later: the stop bar,
                // the pop-up and the red photo stayed up to 11 min on a line
                // producing again. LiveWindow only covers StatsViewer going quiet.
                var restarted = run != null && line
                    .Where(s => s.State == LineState.Producing && s.StartTime >= run[^1].EndTime)
                    .Sum(s => (s.EndTime - s.StartTime).TotalMinutes) >= StopDetector.MinRestartMinutes;
                if (run == null || restarted || now - run[^1].EndTime > LiveWindow)
                {
                    KnownStarts.Remove(id);
                    continue;
                }
                var start = run[0].StartTime;
                // Starts right where the read began: it may go further back.
                var clipped = start >= from - SnapshotMargin && start <= from - SnapshotMargin + TimeSpan.FromMinutes(5);
                if (clipped && KnownStarts.TryGetValue(id, out var known) && known <= start)
                {
                    starts[id] = (known, SilentSince(run, known));
                    continue;
                }
                if (clipped && lookback != Lookbacks[^1])
                {
                    deeper.Add(id);
                    continue;
                }
                starts[id] = (start, SilentSince(run, start));
                if (lookback != Lookbacks[0])
                    KnownStarts[id] = start;
            }
            pending = deeper;
        }

        // Too short (or only a planned break so far): not a stop yet.
        var stopped = starts
            .Where(s => (now - s.Value.Start).TotalMinutes - BreakSchedule.OverlapMinutes(windows, s.Value.Start, now) >= threshold)
            .ToList();
        if (stopped.Count == 0)
            return new Dictionary<string, OngoingStop>();

        var earliest = stopped.Min(s => s.Value.Start);
        var qualifications = await ReadQualificationsAsync(repository, earliest.AddMinutes(-5), now.AddMinutes(1));
        var slots = await repository.GetActiveSlotsAsync();

        var result = new Dictionary<string, OngoingStop>();
        foreach (var (id, (start, silentSince)) in stopped)
        {
            // A qualification saved for this stop (its start, or the start of
            // one of its later poste pieces); the latest wins.
            var qualification = qualifications
                .Where(q => q.MachineId == id && q.StopStart >= start.AddMinutes(-3) && q.StopStart <= now)
                .OrderByDescending(q => q.StopStart)
                .FirstOrDefault();
            // A planned stop wins over a maintenance, as on the run-state photos.
            var slot = slots.Where(e => e.MachineId == id).OrderByDescending(e => e.Kind).FirstOrDefault();
            result[id] = new OngoingStop
            {
                MachineId = id,
                MachineName = byId[id].MachineName,
                Sector = byId[id].Sector,
                Start = start,
                IsNoData = silentSince != null,
                SilentSince = silentSince,
                Qualification = qualification,
                Slot = slot,
            };
        }
        return result;
    }

    private static async Task<List<StopQualification>> ReadQualificationsAsync(ProductionRepository repository, DateTime from, DateTime to)
    {
        try
        {
            return await repository.GetStopQualificationsAsync(from, to);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Causes des arrêts (Planification) illisibles : " + ex.Message);
            return new();
        }
    }
}
