using System.Collections.Concurrent;
using System.Data;
using Dapper;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace SpigaDashboards.App.Data;

// Targets (cibles) to check. The targets a machine may run at are those of
// Paramètres › Cadences. A production at another one (PC01 at 250 g, RIC2 at
// 10 g) has no TRS and its weight deviation means nothing: both are left out
// until someone chooses the right target (TargetChoice, application
// database), applied here on reading like the cadences and the empty bags.
// A target of the list that does not match what the packs weigh is treated
// the same way (ProductionWeightCheck.cs).
// The production database is never changed.
public partial class ProductionRepository
{
    // The version of the application database that brought TargetChoices: the
    // check starts when it was applied, older figures stay as they were.
    private const int TargetCheckSchema = 13;

    private static readonly TimeSpan TargetRulesFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TargetRunsFor = TimeSpan.FromSeconds(60);

    // An undecided run stays to be checked this long after it ended.
    private static readonly TimeSpan TargetLookback = TimeSpan.FromDays(14);

    // Shorter than this, the operator was only passing through a target.
    private static readonly TimeSpan MinTargetRun = TimeSpan.FromMinutes(5);

    // The snapshot that starts or ends a run closes an interval begun before
    // it (at most MaxIntervalSeconds, counted at its middle).
    private static readonly TimeSpan TargetEdge = TimeSpan.FromHours(1);

    private sealed record TargetRules(DateTime Since, IReadOnlyList<TargetChoice> Choices)
    {
        public static TargetRules None { get; } = new(DateTime.MaxValue, Array.Empty<TargetChoice>());
    }

    // Static like DayCache: the repositories are made per account and per
    // request. Keyed by the two databases.
    private static readonly ConcurrentDictionary<string, (DateTime ReadAt, TargetRules Rules)> TargetRulesCache = new();
    private static readonly ConcurrentDictionary<string, (DateTime CheckedTo, DateTime? End)> TargetEnds = new();
    private static readonly ConcurrentDictionary<string, TargetTimeline> TargetTimelines = new();
    private static int _targetRuleFailures;

    private string? _targetKey;

    private string TargetKey => _targetKey ??= Source + "|" + SourceOf(_appData);

    // The choices in force and the start of the check. The application
    // database older than them or out of reach: the last ones read, or none
    // (every figure then as before).
    private async Task<TargetRules> TargetRulesAsync(bool fresh = false)
    {
        var key = TargetKey;
        var now = DateTime.UtcNow;
        var cached = TargetRulesCache.TryGetValue(key, out var hit);
        if (!fresh && cached && now - hit.ReadAt < TargetRulesFor)
            return hit.Rules;
        var rules = cached ? hit.Rules : TargetRules.None;
        try
        {
            rules = await ReadTargetRulesAsync();
            if (rules.Since != DateTime.MaxValue && await CheckWeightsAsync(rules, fresh))
                rules = await ReadTargetRulesAsync();
            Interlocked.Exchange(ref _targetRuleFailures, 0);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _targetRuleFailures) == 1)
                AppLogger.Log("Choix de cibles illisibles (base de l'application) : " + ex.Message);
        }
        TargetRulesCache[key] = (now, rules);
        return rules;
    }

    private sealed class TimeRow
    {
        public DateTime? Time { get; set; }
    }

    private async Task<TargetRules> ReadTargetRulesAsync()
    {
        List<TargetChoice> choices;
        DateTime since;
        using (var app = _appData.CreateConnection())
        {
            if ((await app.QueryFirstOrDefaultAsync<TimeRow>(
                    "SELECT AppliedAt AS Time FROM SchemaVersion WHERE Version = @version", new { version = TargetCheckSchema }))?.Time is not { } applied)
                return TargetRules.None;
            since = applied;
            choices = (await app.QueryAsync<TargetChoice>(@"
SELECT Id, MachineId, ReceivedTarget, ChosenTarget, StartAt, EndAt, ByWeight, MeasuredWeight, ChosenBy, ChosenByName, ChosenAt
FROM TargetChoices WHERE CancelledAt IS NULL ORDER BY StartAt, Id")).ToList();
        }
        if (choices.Any(c => !c.ByWeight))
        {
            using var connection = _connectionFactory.CreateConnection();
            foreach (var choice in choices.Where(c => !c.ByWeight))
                choice.EndAt = await TargetEndAsync(connection, choice);
        }
        return new TargetRules(since, choices);
    }

    // When the machine left the target of a choice: its first bags at another
    // one. Once found it never changes; until then only newer snapshots are read.
    private async Task<DateTime?> TargetEndAsync(IDbConnection connection, TargetChoice choice)
    {
        var key = TargetKey + "|" + choice.Id;
        if (TargetEnds.TryGetValue(key, out var known) && known.End != null)
            return known.End;
        var from = known.CheckedTo > choice.StartAt ? known.CheckedTo : choice.StartAt;
        var d = Dialect.For(_connectionFactory.Provider);
        var checkedTo = DateTime.Now.AddMinutes(-10);
        var end = (await connection.QueryFirstOrDefaultAsync<TimeRow>($@"
SELECT {d.Top(1)} p.tempo_fine AS Time FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine > @from
  AND p.peso_netto_impostato > 0 AND p.totale_confezioni > 0 AND ABS(p.peso_netto_impostato - @received) >= 0.5
ORDER BY p.tempo_fine {d.Limit(1)}", new { line = Line(choice.MachineId), from, received = choice.ReceivedTarget }))?.Time;
        TargetEnds[key] = (checkedTo > from ? checkedTo : from, end);
        return end;
    }

    // What a target received over [from, to] counts as: the one chosen, or
    // itself; Pending = not accepted and nobody has chosen.
    private (double Target, bool Pending) ResolveTarget(TargetRules rules, string machineId, double received, DateTime from, DateTime to)
    {
        if (received <= 0)
            return (received, false);
        // The ranges are cut where these periods begin and end (TargetCuts).
        var middle = from + (to - from) / 2;
        if (rules.Choices.LastOrDefault(c => c.ByWeight && c.Overlaps(machineId, received, middle, middle)) is { } period)
            return (period.ChosenTarget, !period.Decided);
        var choice = rules.Choices
            .Where(c => !c.ByWeight && c.Covers(machineId, received, from - TargetEdge, to + TargetEdge))
            .OrderByDescending(c => c.Covers(machineId, received, from, to))
            .ThenByDescending(c => c.StartAt)
            .FirstOrDefault();
        if (choice != null)
            return (choice.ChosenTarget, false);
        return (received, to > rules.Since && !_settings.IsAcceptedTarget(machineId, received));
    }

    // The choices that change the buckets of this range, for the key of the
    // kept days: a choice made or cancelled reads them again.
    private static string TargetMark(TargetRules rules, IReadOnlyList<string> machines, DateTime from, DateTime to)
        => string.Join(",", rules.Choices
            .Where(c => c.StartAt - TargetEdge <= to && from - TargetEdge <= (c.EndAt ?? DateTime.MaxValue)
                        && machines.Contains(c.MachineId, StringComparer.OrdinalIgnoreCase))
            .Select(c => FormattableString.Invariant($"{c.Id}:{c.ChosenTarget}:{c.Decided}:{c.StartAt:yyyyMMddHHmmss}:{c.EndAt:yyyyMMddHHmmss}")));

    // The rows as read, with the target each one counts as. Two targets of
    // one production that become the same one in a bucket are added up.
    // from, to: what was read, buckets may go further.
    private RawBuckets ApplyTargets(RawBuckets raw, TargetRules rules, BucketSize size, DateTime from, DateTime to)
    {
        (double, bool) Resolve(string machineId, double received, DateTime start, DateTime end)
            => ResolveTarget(rules, machineId, received, start > from ? start : from, end < to ? end : to);

        var length = size == BucketSize.Hour ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
        foreach (var part in raw.Parts)
            (part.TargetNetWeight, part.TargetPending) =
                Resolve(part.MachineId, part.TargetNetWeight, part.StartTime, part.StartTime + length);
        foreach (var lot in raw.Lots)
            (lot.Target, lot.TargetPending) = Resolve(lot.MachineId, lot.Target ?? 0, lot.StartTime, lot.StartTime + length);
        raw.Parts = MergeParts(raw.Parts);
        return raw;
    }

    private static List<BucketPartRow> MergeParts(List<BucketPartRow> parts) => parts
        .GroupBy(p => (p.MachineId, p.StartTime, p.ProductionId, p.TargetNetWeight, p.TargetPending))
        .Select(g => g.Aggregate(Merge))
        .ToList();

    private static BucketPartRow Merge(BucketPartRow a, BucketPartRow b)
    {
        a.TotalBags += b.TotalBags;
        a.BagsUnderTolerance += b.BagsUnderTolerance;
        a.BagsInTolerance += b.BagsInTolerance;
        a.BagsOverTolerance += b.BagsOverTolerance;
        a.BagsIndeterminate += b.BagsIndeterminate;
        a.MetalRejects += b.MetalRejects;
        a.ObservedMinutes += b.ObservedMinutes;
        a.RunMinutes += b.RunMinutes;
        a.PlannedStopMinutes += b.PlannedStopMinutes;
        a.MaxSpeed = Math.Max(a.MaxSpeed, b.MaxSpeed);
        a.SteadyBags += b.SteadyBags;
        a.SteadyMinutes += b.SteadyMinutes;
        a.MediaBags += b.MediaBags;
        a.MediaWeightSum += b.MediaWeightSum;
        return a;
    }

    // ---- what is to be checked ----

    // The targets each line went through, kept in memory: one mark per
    // change. Only the newer snapshots are read at each refresh.
    private sealed class TargetTimeline
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Dictionary<string, List<TargetMarkRow>> Lines { get; } = new(StringComparer.OrdinalIgnoreCase);
        // What the packs of each line weighed, in time order.
        public Dictionary<string, List<WeighedLot>> Lots { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Lines that store no lot, weighed from their running average.
        public HashSet<string> NoLots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTime CheckedTo { get; set; }
        public DateTime LotsTo { get; set; }
        public DateTime ReadAt { get; set; }
        public DateTime FullAt { get; set; }
    }

    private sealed class TargetMarkRow
    {
        public string MachineId { get; set; } = "";
        public DateTime Time { get; set; }
        public double Target { get; set; }
        // First snapshot read of the line: the run began earlier, looked for
        // only if it is to be checked.
        public bool StartUnknown { get; set; }
    }

    // The machines (of the account's scope) that produced at a target not in
    // Paramètres › Cadences, or not the one of their packs, since the check
    // exists, nobody having chosen yet: those still on it first. fresh = read again now (before a choice).
    public async Task<List<TargetRun>> GetTargetRunsAsync(bool fresh = false)
    {
        await OffUiThread.Switch();
        var allowed = await Access.FilterAsync(_connectionFactory);
        var rules = await TargetRulesAsync(fresh);
        if (rules.Since == DateTime.MaxValue)
            return new List<TargetRun>();

        var line = TargetTimelines.GetOrAdd(TargetKey, _ => new TargetTimeline());
        var oldest = OldestTarget(rules);
        var runs = rules.Choices
            .Where(c => c.ByWeight && !c.Decided && allowed(c.MachineId) && !(c.EndAt <= oldest) && _settings.IsAcceptedTarget(c.MachineId, c.ReceivedTarget))
            .Select(c => new TargetRun(c.MachineId, c.ReceivedTarget, c.StartAt, c.EndAt) { ByWeight = true, MeasuredWeight = c.MeasuredWeight })
            .ToList();
        await line.Gate.WaitAsync();
        try
        {
            using var connection = _connectionFactory.CreateConnection();
            await RefreshTimelineAsync(connection, line, oldest, fresh: false);
            foreach (var (machineId, marks) in line.Lines)
            {
                if (!allowed(machineId))
                    continue;
                for (var i = 0; i < marks.Count; i++)
                {
                    var mark = marks[i];
                    DateTime? end = i + 1 < marks.Count ? marks[i + 1].Time : null;
                    if (end <= oldest || _settings.IsAcceptedTarget(machineId, mark.Target))
                        continue;
                    if (mark.StartUnknown)
                        await FindTargetStartAsync(connection, mark);
                    var last = (end ?? DateTime.MaxValue).AddSeconds(-1);
                    if (rules.Choices.Any(c => !c.ByWeight && c.Covers(machineId, mark.Target, mark.Time, last)))
                        continue;
                    if (await DescribeRunAsync(connection, new TargetRun(machineId, mark.Target, mark.Time, end)) is { } run)
                        runs.Add(run);
                }
            }
        }
        finally
        {
            line.Gate.Release();
        }
        return runs.OrderByDescending(r => r.Ongoing).ThenByDescending(r => r.Start).ToList();
    }

    // Adds to the timeline the target changes of the snapshots not read yet.
    // Rows with no bag are left out: StatsViewer writes such a row of an old
    // production when it reconnects, with that production's target.
    private async Task ReadTargetMarksAsync(IDbConnection connection, TargetTimeline line, DateTime oldest)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var now = DateTime.Now;
        // The last minutes again: rows may come in a little late.
        var since = line.CheckedTo == default ? oldest : line.CheckedTo.AddMinutes(-10);
        var rows = await connection.QueryAsync<TargetMarkRow>($@"
SELECT x.MachineId, x.Time, x.Target FROM (
    SELECT p.numero_linea AS MachineId, p.tempo_fine AS Time, CAST(p.peso_netto_impostato AS {d.Float}) AS Target,
           LAG(CAST(p.peso_netto_impostato AS {d.Float})) OVER (PARTITION BY p.numero_linea ORDER BY p.tempo_fine, p.progressivo) AS Prev
    FROM produzione p
    WHERE p.numero_linea IN (SELECT MachineId FROM Machines WHERE IsActive = 1)
      AND p.tempo_fine >= @since AND p.peso_netto_impostato > 0 AND p.totale_confezioni > 0
) x
WHERE x.Prev IS NULL OR ABS(x.Target - x.Prev) >= 0.5
ORDER BY x.MachineId, x.Time", new { since });

        foreach (var marks in line.Lines.Values)
            marks.RemoveAll(m => m.Time >= since);
        foreach (var row in rows)
        {
            row.MachineId = row.MachineId.Trim();
            if (!line.Lines.TryGetValue(row.MachineId, out var marks))
                line.Lines[row.MachineId] = marks = new List<TargetMarkRow>();
            if (marks.Count > 0 && TargetRun.Same(marks[^1].Target, row.Target))
                continue;
            row.StartUnknown = marks.Count == 0;
            marks.Add(row);
        }
        // Older runs are no longer checked; the one in progress stays.
        foreach (var marks in line.Lines.Values)
            while (marks.Count > 1 && marks[1].Time < oldest)
                marks.RemoveAt(0);
        line.CheckedTo = now;
    }

    // The run was already going on at the first snapshot read: where it began.
    private async Task FindTargetStartAsync(IDbConnection connection, TargetMarkRow mark)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var line = Line(mark.MachineId);
        var dataStart = _settings.DataStartDate;
        var other = (await connection.QueryFirstOrDefaultAsync<TimeRow>($@"
SELECT {d.Top(1)} p.tempo_fine AS Time FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine < @at AND p.tempo_fine >= @dataStart
  AND p.peso_netto_impostato > 0 AND p.totale_confezioni > 0 AND ABS(p.peso_netto_impostato - @target) >= 0.5
ORDER BY p.tempo_fine DESC {d.Limit(1)}", new { line, at = mark.Time, target = mark.Target, dataStart }))?.Time;
        var first = (await connection.QueryFirstOrDefaultAsync<TimeRow>($@"
SELECT {d.Top(1)} p.tempo_fine AS Time FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine > @after AND p.tempo_fine <= @at
  AND p.peso_netto_impostato > 0 AND p.totale_confezioni > 0
ORDER BY p.tempo_fine {d.Limit(1)}", new { line, after = other ?? dataStart.AddSeconds(-1), at = mark.Time }))?.Time;
        mark.Time = first ?? mark.Time;
        mark.StartUnknown = false;
    }

    private sealed class RunPartRow
    {
        public long MinBags { get; set; }
        public long MaxBags { get; set; }
        public DateTime? Started { get; set; }
        public DateTime? Last { get; set; }
        public double? Media { get; set; }
    }

    private sealed class RunWeightRow
    {
        public long? Bags { get; set; }
        public double? WeightSum { get; set; }
    }

    // The run with what its packs weigh over its last day, or null when it is
    // not worth an alert: too short, or no bag made.
    private async Task<TargetRun?> DescribeRunAsync(IDbConnection connection, TargetRun run)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var line = Line(run.MachineId);
        var to = run.End ?? DateTime.Now.AddMinutes(1);
        var last = (await connection.QueryFirstOrDefaultAsync<TimeRow>($@"
SELECT {d.Top(1)} p.tempo_fine AS Time FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine >= @start AND p.tempo_fine < @to
ORDER BY p.tempo_fine DESC {d.Limit(1)}", new { line, start = run.Start, to }))?.Time;
        if (last == null || (run.End ?? last.Value) - run.Start < MinTargetRun)
            return null;
        var from = last.Value.AddDays(-1) > run.Start ? last.Value.AddDays(-1) : run.Start;
        var parameters = new { line, from, to, received = run.Received };
        var parts = (await connection.QueryAsync<RunPartRow>($@"
SELECT CAST(MIN(p.totale_confezioni) AS BIGINT) AS MinBags, CAST(MAX(p.totale_confezioni) AS BIGINT) AS MaxBags,
       MIN(p.tempo_inizio) AS Started, MAX(p.tempo_fine) AS Last, AVG(CAST(p.media_totale AS {d.Float})) AS Media
FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine >= @from AND p.tempo_fine < @to
  AND p.totale_confezioni > 0 AND ABS(p.peso_netto_impostato - @received) < 0.5
GROUP BY p.ID_produzione", parameters)).ToList();
        if (parts.Sum(p => p.Started >= from ? p.MaxBags : p.MaxBags - p.MinBags) <= 0)
            return null;

        double? weight = null;
        if (await HasLotTableAsync(connection, d))
        {
            var lots = await connection.QueryFirstOrDefaultAsync<RunWeightRow>($@"
SELECT CAST(SUM(l.dimensione) AS BIGINT) AS Bags, SUM(CAST(l.media_effettiva AS {d.Float}) * l.dimensione) AS WeightSum
FROM lotto l
WHERE l.ora_fine >= @from AND l.ora_fine < @to AND SUBSTRING(l.ID_produzione, 1, 4) = @line
  AND l.dimensione > 0 AND l.media_effettiva > 0", parameters);
            if (lots is { Bags: > 0, WeightSum: { } sum })
                weight = sum / lots.Bags.Value;
        }
        // No lot: the running average, only of a production started inside
        // the run (else it mixes the bags of another target).
        weight ??= parts.Where(p => p.Media > 0 && p.Started >= run.Start.AddMinutes(-10)).OrderByDescending(p => p.Last).FirstOrDefault()?.Media;
        return run with { MeasuredWeight = weight };
    }

    // ---- choosing ----

    // The choices in force of the account's machines, newest first.
    public async Task<List<TargetChoice>> GetTargetChoicesAsync(DateTime chosenSince)
    {
        await OffUiThread.Switch();
        var allowed = await Access.FilterAsync(_connectionFactory);
        return (await TargetRulesAsync()).Choices
            .Where(c => c.Decided && c.ChosenAt >= chosenSince && allowed(c.MachineId))
            .OrderByDescending(c => c.ChosenAt)
            .ToList();
    }

    // The run counts at this target from now on, in every figure. Who chose
    // it is kept and audited. The caller checks the right and the target.
    // False = somebody chose meanwhile.
    public async Task<bool> ChooseTargetAsync(TargetRun run, double chosen, ChangeAuthor author)
    {
        await OffUiThread.Switch();
        await Access.DemandAsync(_connectionFactory, run.MachineId);
        using var connection = _appData.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var values = new
        {
            machineId = run.MachineId, received = run.Received, chosen, start = WholeSecond(run.Start),
            login = author.Login, name = author.Name, now = WholeSecond(DateTime.Now),
        };
        var inserted = run.ByWeight
            ? await connection.ExecuteAsync(@"
UPDATE TargetChoices SET ChosenTarget = @chosen, ChosenBy = @login, ChosenByName = @name, ChosenAt = @now
WHERE MachineId = @machineId AND ReceivedTarget = @received AND StartAt = @start AND ByWeight = 1 AND ChosenAt IS NULL AND CancelledAt IS NULL",
                values, transaction)
            : await connection.ExecuteAsync(@"
INSERT INTO TargetChoices (MachineId, ReceivedTarget, ChosenTarget, StartAt, ChosenBy, ChosenByName, ChosenAt)
SELECT @machineId, @received, @chosen, @start, @login, @name, @now
WHERE NOT EXISTS (SELECT 1 FROM TargetChoices
                  WHERE MachineId = @machineId AND ReceivedTarget = @received AND StartAt = @start AND ByWeight = 0 AND CancelledAt IS NULL)",
                values, transaction);
        if (inserted > 0)
            await AuditRows.WriteAsync(connection, transaction, author, AuditRows.ModuleConditionnement, AuditRows.TargetChosen,
                run.MachineId, $"{Grams(run.Received)} reçue" + (run is { ByWeight: true, MeasuredWeight: { } w } ? $", poids mesuré {Grams(Math.Round(w))}" : ""),
                $"{Grams(chosen)} {(TargetRun.Same(chosen, run.Received) ? "confirmée " : "")}à partir du {run.Start:dd/MM/yyyy HH:mm}");
        transaction.Commit();
        ForgetTargets();
        return inserted > 0;
    }

    // Cancelled: the target is to be checked again. False = already cancelled.
    public async Task<bool> CancelTargetChoiceAsync(TargetChoice choice, ChangeAuthor author)
    {
        await OffUiThread.Switch();
        await Access.DemandAsync(_connectionFactory, choice.MachineId);
        using var connection = _appData.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var updated = await connection.ExecuteAsync(
            "UPDATE TargetChoices SET CancelledBy = @login, CancelledAt = @now WHERE Id = @id AND CancelledAt IS NULL",
            new { id = choice.Id, login = author.Login, now = WholeSecond(DateTime.Now) }, transaction);
        if (updated > 0 && choice.ByWeight)
            await connection.ExecuteAsync(@"
INSERT INTO TargetChoices (MachineId, ReceivedTarget, ChosenTarget, StartAt, EndAt, ByWeight, MeasuredWeight, ChosenBy, ChosenByName)
SELECT MachineId, ReceivedTarget, ReceivedTarget, StartAt, EndAt, 1, MeasuredWeight, '', '' FROM TargetChoices WHERE Id = @id", new { id = choice.Id }, transaction);
        if (updated > 0)
            await AuditRows.WriteAsync(connection, transaction, author, AuditRows.ModuleConditionnement, AuditRows.TargetChoiceCancelled,
                choice.MachineId, Grams(choice.ChosenTarget), $"{Grams(choice.ReceivedTarget)} reçue, à vérifier");
        transaction.Commit();
        ForgetTargets();
        return updated > 0;
    }

    // Read again at the next figure (here at once, on the other PCs within
    // TargetRulesFor).
    private static void ForgetTargets()
    {
        ClearDayCache();
    }

    private static string Grams(double g) => g.ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("fr-FR")) + " g";

    private static DateTime WholeSecond(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second);
}
