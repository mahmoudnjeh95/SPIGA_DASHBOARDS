using System.Data;
using Dapper;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace SpigaDashboards.App.Data;

// A target of the list that is not the one of the packs: 400 g typed on the
// machine while it fills 500 g, or the product changed and the target did
// not. Only the packs tell: several lots in a row more than OffWeight away
// from the target. Each such period is written in TargetChoices (nobody
// having chosen yet), so every screen and PC leaves out the same bags, and
// keeps doing so once the lots are no longer looked at.
public partial class ProductionRepository
{
    // 35 days of lots (38 700, 16/12/2026): normal ones stay within 5 % of
    // their target; 25 or so were further off, the lot under way at a change
    // of target, and at most 2 in a row (PC02, counter reset by StatsViewer).
    private const double OffWeight = 0.10;
    private const int OffLots = 3;
    // Back on the target for this many lots: the period is over.
    private const int GoodLots = 2;

    // Lots can be uploaded late: the last hours are read again each time, and
    // everything (a target corrected in stats too) once an hour.
    private static readonly TimeSpan LateLots = TimeSpan.FromHours(2);
    private static readonly TimeSpan TimelineFor = TimeSpan.FromHours(1);

    private static int _weightCheckFailures;

    private sealed class WeighedLot
    {
        public string MachineId { get; set; } = "";
        public DateTime EndTime { get; set; }
        public long Bags { get; set; }
        public double Average { get; set; }
    }

    private sealed class MediaRow
    {
        public DateTime Time { get; set; }
        public string Production { get; set; } = "";
        public double Target { get; set; }
        public long Total { get; set; }
        public double? Media { get; set; }
    }

    // FromRunStart: off since the machine was set on this target.
    private sealed record OffPeriod(DateTime Start, bool FromRunStart, DateTime? End, double Measured);

    // Compares the packs of the last days with their target and updates the
    // periods to check. True = something changed. Never fails a figure.
    private async Task<bool> CheckWeightsAsync(TargetRules rules, bool fresh)
    {
        var line = TargetTimelines.GetOrAdd(TargetKey, _ => new TargetTimeline());
        // Somebody is already at it: the periods known so far will do.
        if (!await line.Gate.WaitAsync(fresh ? Timeout.Infinite : 0))
            return false;
        try
        {
            if (!fresh && DateTime.UtcNow - line.ReadAt < TargetRunsFor)
                return false;
            using var connection = _connectionFactory.CreateConnection();
            var oldest = OldestTarget(rules);
            await RefreshTimelineAsync(connection, line, oldest, fresh);
            var changed = await SavePeriodsAsync(connection, line, rules, oldest);
            Interlocked.Exchange(ref _weightCheckFailures, 0);
            return changed;
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _weightCheckFailures) == 1)
                AppLogger.Log("Contrôle du poids des paquets impossible : " + ex.Message);
            return false;
        }
        finally
        {
            line.Gate.Release();
        }
    }

    private static DateTime OldestTarget(TargetRules rules)
    {
        var oldest = DateTime.Now - TargetLookback;
        return oldest < rules.Since ? rules.Since : oldest;
    }

    // The targets and lots since the last reading (Gate held).
    private async Task RefreshTimelineAsync(IDbConnection connection, TargetTimeline line, DateTime oldest, bool fresh)
    {
        var now = DateTime.UtcNow;
        if (!fresh && now - line.ReadAt < TargetRunsFor)
            return;
        if (now - line.FullAt >= TimelineFor)
        {
            line.Lines.Clear();
            line.Lots.Clear();
            line.CheckedTo = default;
            line.LotsTo = default;
            line.FullAt = now;
        }
        await ReadTargetMarksAsync(connection, line, oldest);
        await ReadWeighedLotsAsync(connection, line, oldest);
        line.ReadAt = now;
    }

    private async Task ReadWeighedLotsAsync(IDbConnection connection, TargetTimeline line, DateTime oldest)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var now = DateTime.Now;
        var full = line.LotsTo == default;
        var since = full ? oldest : line.LotsTo - LateLots;
        if (since < oldest)
            since = oldest;
        foreach (var lots in line.Lots.Values)
            lots.RemoveAll(l => l.EndTime >= since || l.EndTime < oldest);

        var rows = new List<WeighedLot>();
        if (await HasLotTableAsync(connection, d))
            rows.AddRange(await connection.QueryAsync<WeighedLot>($@"
SELECT SUBSTRING(l.ID_produzione, 1, 4) AS MachineId, l.ora_fine AS EndTime, CAST(l.dimensione AS BIGINT) AS Bags,
       CAST(l.media_effettiva AS {d.Float}) AS Average
FROM lotto l
WHERE l.ora_fine >= @since AND l.ora_fine < @until AND l.dimensione > 0 AND l.media_effettiva > 0
  AND SUBSTRING(l.ID_produzione, 1, 4) IN (SELECT MachineId FROM Machines WHERE IsActive = 1)", new { since, until = now.AddMinutes(1) }));
        // A line without any lot (RIC1) is told on the full reading.
        if (full)
        {
            line.NoLots.Clear();
            line.NoLots.UnionWith(line.Lines.Keys.Except(rows.Select(r => r.MachineId.Trim()), StringComparer.OrdinalIgnoreCase));
        }
        foreach (var machineId in line.NoLots)
            rows.AddRange(await WeighFromAverageAsync(connection, machineId, since, now));

        foreach (var lots in rows.GroupBy(r => r.MachineId.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            if (!line.Lots.TryGetValue(lots.Key, out var known))
                line.Lots[lots.Key] = known = new List<WeighedLot>();
            known.AddRange(lots.OrderBy(l => l.EndTime));
        }
        line.LotsTo = now;
    }

    // A line that stores no lot: what the bags made between two snapshots
    // weigh, from the running average (bags x average, before and after).
    // Enough bags each time for the rounding of the average (0.1 g over the
    // whole production) to stay under about 2 %.
    private async Task<List<WeighedLot>> WeighFromAverageAsync(IDbConnection connection, string machineId, DateTime since, DateTime now)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var rows = await connection.QueryAsync<MediaRow>($@"
SELECT p.tempo_fine AS Time, RTRIM(p.ID_produzione) AS Production, CAST(p.peso_netto_impostato AS {d.Float}) AS Target,
       CAST(p.totale_confezioni AS BIGINT) AS Total, CAST(p.media_totale AS {d.Float}) AS Media
FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine >= @since AND p.tempo_fine < @until
  AND p.totale_confezioni > 0 AND p.peso_netto_impostato > 0
ORDER BY p.tempo_fine, p.progressivo", new { line = Line(machineId), since, until = now.AddMinutes(1) });
        var blocks = new List<WeighedLot>();
        MediaRow? from = null;
        foreach (var row in rows)
        {
            if (row.Media is not > 0)
            {
                from = null;
                continue;
            }
            if (from == null || from.Production != row.Production || !TargetRun.Same(from.Target, row.Target) || row.Total < from.Total)
            {
                from = row;
                continue;
            }
            var bags = row.Total - from.Total;
            if (bags < Math.Max(100, 5 * row.Total / row.Target))
                continue;
            var average = (row.Media.Value * row.Total - from.Media!.Value * from.Total) / bags;
            if (average > 0)
                blocks.Add(new WeighedLot { MachineId = machineId, EndTime = row.Time, Bags = bags, Average = average });
            from = row;
        }
        return blocks;
    }

    // The periods of one run (a machine staying on one accepted target) in
    // which the packs weigh something else. lots in time order.
    private static List<OffPeriod> OffPeriods(IEnumerable<WeighedLot> lots, double target, double tare, DateTime runStart, DateTime? runEnd)
    {
        var found = new List<OffPeriod>();
        var off = new List<WeighedLot>();
        DateTime? lastGood = null, start = null;
        var (count, good) = (0, 0);

        void Close(DateTime? end)
        {
            if (count >= OffLots && off[^1].EndTime - (start ?? runStart) >= MinTargetRun)
            {
                var recent = off.Where(l => l.EndTime >= off[^1].EndTime.AddDays(-1)).ToList();
                found.Add(new OffPeriod(start ?? runStart, start == null, end, recent.Sum(l => l.Average * l.Bags) / recent.Sum(l => l.Bags)));
            }
            off.Clear();
            (count, good) = (0, 0);
        }

        // Two lots closed at the same instant (a StatsViewer restart) count once.
        foreach (var same in lots.GroupBy(l => l.EndTime))
        {
            if (same.All(l => Math.Abs(l.Average - tare - target) > OffWeight * target))
            {
                if (count == 0)
                    start = lastGood;
                off.AddRange(same);
                (count, good) = (count + 1, 0);
                continue;
            }
            if (count > 0 && (count < OffLots || ++good >= GoodLots))
                Close(AfterLot(off[^1]));
            lastGood = AfterLot(same.First());
        }
        if (count > 0)
            Close(runEnd);
        return found;
    }

    // Whole lots on each side of an edge: lots are placed by their end.
    private static DateTime AfterLot(WeighedLot lot) => WholeSecond(lot.EndTime).AddSeconds(1);

    // Brings TargetChoices in line with the periods found (Gate held).
    private async Task<bool> SavePeriodsAsync(IDbConnection connection, TargetTimeline line, TargetRules rules, DateTime oldest)
    {
        var rows = rules.Choices.Where(c => c.ByWeight).ToList();
        var matched = new HashSet<long>();
        var commands = new List<(string Sql, object Values)>();
        foreach (var (machineId, marks) in line.Lines)
        {
            if (!line.Lots.TryGetValue(machineId, out var lots) || lots.Count == 0)
                continue;
            for (var i = 0; i < marks.Count; i++)
            {
                var mark = marks[i];
                DateTime? end = i + 1 < marks.Count ? marks[i + 1].Time : null;
                if (!_settings.IsAcceptedTarget(machineId, mark.Target))
                    continue;
                var inRun = lots.Where(l => l.EndTime >= mark.Time && (end == null || l.EndTime < end));
                foreach (var period in OffPeriods(inRun, mark.Target, _settings.FindTare(machineId, mark.Target), mark.Time, end))
                {
                    // Already off at the first snapshot read: it may have begun earlier.
                    var startUnknown = period.FromRunStart && mark.StartUnknown;
                    var start = WholeSecond(period.FromRunStart && !startUnknown
                        ? await BeforeRunAsync(connection, machineId, mark.Time) : period.Start);
                    var periodEnd = period.End is { } e ? WholeSecond(e) : (DateTime?)null;
                    var measured = Math.Round(period.Measured, 1);
                    var row = rows
                        .Where(r => !matched.Contains(r.Id) && r.Overlaps(machineId, mark.Target, start, periodEnd ?? DateTime.MaxValue))
                        .OrderByDescending(r => r.Decided).ThenBy(r => r.StartAt).FirstOrDefault();
                    if (row == null)
                    {
                        commands.Add((@"
INSERT INTO TargetChoices (MachineId, ReceivedTarget, ChosenTarget, StartAt, EndAt, ByWeight, MeasuredWeight, ChosenBy, ChosenByName)
SELECT @machineId, @target, @target, @start, @end, 1, @measured, '', ''
WHERE NOT EXISTS (SELECT 1 FROM TargetChoices
                  WHERE MachineId = @machineId AND ReceivedTarget = @target AND ByWeight = 1 AND CancelledAt IS NULL
                    AND StartAt < @until AND (EndAt IS NULL OR EndAt > @start))",
                            new { machineId, target = mark.Target, start, end = periodEnd, until = periodEnd ?? DateTime.Now, measured }));
                        continue;
                    }
                    matched.Add(row.Id);
                    // Lots come in late: the start may move until someone chooses.
                    // Small moves are left alone: it is in the link of the alert.
                    var moved = !row.Decided && !startUnknown && (start - row.StartAt).Duration() > TimeSpan.FromHours(1);
                    var from = moved ? start : row.StartAt;
                    var weight = row.Decided || (row.MeasuredWeight is { } w && Math.Abs(w - measured) < 1) ? row.MeasuredWeight : measured;
                    if (moved || row.EndAt != periodEnd || weight != row.MeasuredWeight)
                        commands.Add(("UPDATE TargetChoices SET StartAt = @from, EndAt = @end, MeasuredWeight = @weight WHERE Id = @id AND CancelledAt IS NULL",
                            new { id = row.Id, from, end = periodEnd, weight }));
                }
            }
        }

        // No longer found: the lots or the target were corrected since, or the
        // period is now older than what is read.
        foreach (var row in rows.Where(r => !matched.Contains(r.Id) && line.Lots.TryGetValue(r.MachineId, out var lots) && lots.Count > 0))
        {
            if (row.StartAt < oldest)
            {
                if (row.EndAt == null)
                    commands.Add(("UPDATE TargetChoices SET EndAt = @end WHERE Id = @id AND EndAt IS NULL", new { id = row.Id, end = WholeSecond(oldest) }));
            }
            else if (!row.Decided)
                commands.Add(("DELETE FROM TargetChoices WHERE Id = @id AND ChosenAt IS NULL", new { id = row.Id }));
            else if (row.EndAt != row.StartAt)
                commands.Add(("UPDATE TargetChoices SET EndAt = StartAt WHERE Id = @id", new { id = row.Id }));
        }
        if (commands.Count == 0)
            return false;

        var changed = 0;
        using var app = _appData.CreateConnection();
        app.Open();
        using var transaction = app.BeginTransaction();
        foreach (var (sql, values) in commands)
            changed += await app.ExecuteAsync(sql, values, transaction);
        transaction.Commit();
        return changed > 0;
    }

    // The first snapshot on a target closes an interval begun at the one
    // before: the period starts right after that one.
    private async Task<DateTime> BeforeRunAsync(IDbConnection connection, string machineId, DateTime start)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var before = (await connection.QueryFirstOrDefaultAsync<TimeRow>($@"
SELECT {d.Top(1)} p.tempo_fine AS Time FROM produzione p
WHERE p.numero_linea = @line AND p.tempo_fine < @start AND p.tempo_fine >= @from
ORDER BY p.tempo_fine DESC {d.Limit(1)}", new { line = Line(machineId), start, from = start.AddSeconds(-MaxIntervalSeconds) }))?.Time;
        return before?.AddSeconds(1) ?? start;
    }

    // ---- figures ----

    // Where the periods of a machine begin or end inside a range: the range is
    // read in pieces there, so each bag counts at the target of its period.
    private static List<DateTime> TargetCuts(TargetRules rules, string machineId, DateTime from, DateTime to)
        => rules.Choices
            .Where(c => c.ByWeight && c.EndAt != c.StartAt && string.Equals(c.MachineId, machineId.Trim(), StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => new[] { c.StartAt, c.EndAt ?? DateTime.MaxValue })
            .Where(t => t > from && t < to)
            .Distinct().Order().ToList();

    // The buckets of at most a day, with the target each bag counts at.
    private async Task<List<ProductionBucket>> ReadBucketsAsync(
        IReadOnlyList<string> machines, BucketSize size, DateTime from, DateTime to, bool includeWeights, TargetRules rules, bool stored)
    {
        var cuts = machines.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(m => (Machine: m, Times: TargetCuts(rules, m, from, to)))
            .Where(c => c.Times.Count > 0).ToList();
        var whole = cuts.Count == 0 ? machines : machines.Except(cuts.Select(c => c.Machine), StringComparer.OrdinalIgnoreCase).ToList();
        var raw = stored ? await StoredDayAsync(whole, size, from, includeWeights) : null;
        raw = ApplyTargets(raw ?? await QueryRawAsync(whole, size, from, to, includeWeights), rules, size, from, to);
        foreach (var (machine, times) in cuts)
        {
            var start = from;
            foreach (var end in times.Append(to))
            {
                var piece = ApplyTargets(await QueryRawAsync(new[] { machine }, size, start, end, includeWeights), rules, size, start, end);
                raw.Parts.AddRange(piece.Parts);
                raw.Lots.AddRange(piece.Lots);
                start = end;
            }
        }
        if (cuts.Count > 0)
            raw.Parts = MergeParts(raw.Parts);
        return BuildBuckets(raw, size);
    }
}
