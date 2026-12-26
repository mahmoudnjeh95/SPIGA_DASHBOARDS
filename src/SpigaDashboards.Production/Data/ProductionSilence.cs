using System.Data;
using Dapper;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace SpigaDashboards.App.Data;

// Silent time: a line StatsViewer had no snapshot of (machine switched off,
// cable or network down, StatsViewer PC off). The bucket query only counts
// the time between snapshots up to MaxIntervalSeconds apart, so a longer
// silence, or one still going on, was neither run nor stop time and left the
// TRS untouched (RIC1, 04/12 17:53 -> 07/12 11:09). It is now stop time, like
// a line that sends snapshots with its counter frozen, until it is qualified
// "PlanifiÃ©" (Pas de production prÃ©vue, Maintenance prÃ©ventive) in
// Qualification des arrÃªts, which takes it out of the required time.
// A silence across which the same production's counter moved stays out:
// the line made bags in it, nobody knows when (LineState.Unplaced).
public partial class ProductionRepository
{
    // A snapshot of a line at an edge of a silence.
    private sealed class SilencePoint
    {
        public string MachineId { get; set; } = "";
        public DateTime Time { get; set; }
        public string Production { get; set; } = "";
        public long Total { get; set; }
        public double? Target { get; set; }
        public string? Article { get; set; }
    }

    // One line's silence in [from, to), attributed to the production of the
    // snapshot that ends it (the one before it when still going on), as the
    // bucket query does with an interval.
    private sealed record SilentSpan(string MachineId, DateTime Start, DateTime End, SilencePoint Owner);

    private sealed class SilenceRow
    {
        public string MachineId { get; set; } = "";
        public object? RawTime { get; set; }
        public DateTime Time => AsTime(RawTime) ?? default;
        public string Production { get; set; } = "";
        public long Total { get; set; }
        public double? Target { get; set; }
        public string? Article { get; set; }
        public object? RawPrevTime { get; set; }
        public DateTime? PrevTime => AsTime(RawPrevTime);
        public string? PrevProduction { get; set; }
        public long? PrevTotal { get; set; }
        public object? RawNextTime { get; set; }
        public DateTime? NextTime => AsTime(RawNextTime);

        public SilencePoint Point => new() { MachineId = MachineId, Time = Time, Production = Production, Total = Total, Target = Target, Article = Article };
    }

    private sealed class EdgeRow
    {
        public string MachineId { get; set; } = "";
        public object? PrevRawTime { get; set; }
        public DateTime? PrevTime => AsTime(PrevRawTime);
        public string? PrevProduction { get; set; }
        public long? PrevTotal { get; set; }
        public double? PrevTarget { get; set; }
        public string? PrevArticle { get; set; }
        public object? NextRawTime { get; set; }
        public DateTime? NextTime => AsTime(NextRawTime);
        public string? NextProduction { get; set; }
        public long? NextTotal { get; set; }
        public double? NextTarget { get; set; }
        public string? NextArticle { get; set; }

        public SilencePoint? Prev => PrevTime is { } t
            ? new() { MachineId = MachineId, Time = t, Production = PrevProduction ?? "", Total = PrevTotal ?? 0, Target = PrevTarget, Article = PrevArticle }
            : null;

        public SilencePoint? Next => NextTime is { } t
            ? new() { MachineId = MachineId, Time = t, Production = NextProduction ?? "", Total = NextTotal ?? 0, Target = NextTarget, Article = NextArticle }
            : null;
    }

    // SQLite gives the dev database's text timestamps back as text.
    private static DateTime? AsTime(object? value) => value switch
    {
        DateTime t => t,
        string s when s.Length > 0 => DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    // Each line's last snapshot before `before` (since DataStartDate) and
    // first one at or after `after`: index seeks, however long ago.
    private async Task<Dictionary<string, EdgeRow>> EdgesAsync(IDbConnection connection, IReadOnlyCollection<string> machines, DateTime before, DateTime after)
    {
        var d = Dialect.For(_connectionFactory.Provider);
        var fields = new (string Name, string Expression)[]
        {
            ("RawTime", "p.tempo_fine"),
            ("Production", "RTRIM(p.ID_produzione)"),
            ("Total", "COALESCE(p.totale_confezioni, 0)"),
            ("Target", $"CAST(p.peso_netto_impostato AS {d.Float})"),
            ("Article", "COALESCE(NULLIF(RTRIM(p.codice_articolo), ''), SUBSTRING(p.ID_produzione, 5, 20))"),
        };
        string Edge(string prefix, string condition, string order) => string.Join(",\n", fields.Select(f =>
            $"       (SELECT {d.Top(1)} {f.Expression} FROM produzione p WHERE p.numero_linea = m.MachineId AND {condition}"
            + $" ORDER BY p.tempo_fine {order}, p.progressivo {order} {d.Limit(1)}) AS {prefix}{f.Name}"));
        var sql = $@"
SELECT m.MachineId,
{Edge("Prev", "p.tempo_fine >= @dataStart AND p.tempo_fine < @before", "DESC")},
{Edge("Next", "p.tempo_fine >= @after", "ASC")}
FROM Machines m WHERE m.MachineId IN @machineIds";
        var rows = await connection.QueryAsync<EdgeRow>(sql,
            new { machineIds = machines.ToList(), dataStart = _settings.DataStartDate, before, after });
        return rows.Select(r => { r.MachineId = r.MachineId.Trim(); return r; })
            .GroupBy(r => r.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    // Counter moved across the silence: same production, counting up, or
    // reset by the machine (under half) with bags since; and no more bags
    // than the line could make in the silence. More is a counter rewritten
    // while nothing was recorded, not production: the silence is stop time.
    // (Weighers restarted with older totals after the Stiavelli PC was off,
    // 20/12 12:40 -> 21/12 10:11: PC02 732 182 -> 270 233, 210 bags/min,
    // left out as a "reset" while PC03, 663 091 -> 640 075, counted.)
    private bool MovedAcross(SilencePoint a, SilencePoint b)
    {
        if (a.Production != b.Production)
            return false;
        var made = b.Total > a.Total ? b.Total - a.Total
            : b.Total > 0 && 2 * b.Total < a.Total ? b.Total
            : 0;
        return made > 0 && made <= MaxBagsIn(a.MachineId, b.Target ?? a.Target ?? 0, b.Time - a.Time);
    }

    // The line's cadence for that weight (Paramètres) with SilenceRateMargin
    // for a line running above it, else MaxBagsPerMinute, over the silence.
    private double MaxBagsIn(string machineId, double targetWeight, TimeSpan length)
    {
        var rate = _settings.FindNominalRate(machineId, targetWeight);
        return (rate > 0 ? rate * SilenceRateMargin : MaxBagsPerMinute) * length.TotalMinutes;
    }

    // Lines run up to about 1.4x their cadence in short bursts (couscous
    // 70/min at 50), never over a whole silence.
    private const double SilenceRateMargin = 1.5;

    // The silences of these lines in [from, to) (and before now): gaps
    // between snapshots longer than MaxIntervalSeconds, and the time since a
    // line's last snapshot when it is past NoDataSeconds. Shorter gaps
    // between snapshots are already counted by the bucket query.
    private async Task<List<SilentSpan>> SilentSpansAsync(IDbConnection connection, IReadOnlyList<string> machines, DateTime from, DateTime to)
    {
        var now = DateTime.Now;
        if (from < _settings.DataStartDate)
            from = _settings.DataStartDate;
        var until = to < now ? to : now;
        var spans = new List<SilentSpan>();
        if (until <= from || machines.Count == 0)
            return spans;

        var d = Dialect.For(_connectionFactory.Provider);
        var (lineFilter, filterParams) = LineFilter(machines);
        const string byLine = "PARTITION BY p.numero_linea ORDER BY p.tempo_fine, p.progressivo";
        var sql = $@"
WITH s AS (
    SELECT p.numero_linea AS MachineId, p.tempo_fine AS RawTime, RTRIM(p.ID_produzione) AS Production,
           COALESCE(p.totale_confezioni, 0) AS Total, CAST(p.peso_netto_impostato AS {d.Float}) AS Target,
           COALESCE(NULLIF(RTRIM(p.codice_articolo), ''), SUBSTRING(p.ID_produzione, 5, 20)) AS Article,
           LAG(p.tempo_fine) OVER ({byLine}) AS RawPrevTime,
           LAG(RTRIM(p.ID_produzione)) OVER ({byLine}) AS PrevProduction,
           LAG(COALESCE(p.totale_confezioni, 0)) OVER ({byLine}) AS PrevTotal,
           LEAD(p.tempo_fine) OVER ({byLine}) AS RawNextTime
    FROM produzione p
    WHERE {string.Format(lineFilter, "p.numero_linea")} AND p.tempo_fine >= @from AND p.tempo_fine < @to
)
SELECT * FROM s
WHERE s.RawPrevTime IS NULL OR s.RawNextTime IS NULL OR {d.Seconds("s.RawPrevTime", "s.RawTime")} > {MaxIntervalSeconds}";
        var parameters = new DynamicParameters(filterParams);
        parameters.Add("from", from);
        parameters.Add("to", until);
        var rows = (await connection.QueryAsync<SilenceRow>(sql, parameters)).ToList();
        foreach (var r in rows)
            r.MachineId = r.MachineId.Trim();
        var edges = await EdgesAsync(connection, machines, from, until);

        void Add(SilencePoint a, SilencePoint? b)
        {
            var end = b?.Time ?? now;
            var length = (end - a.Time).TotalSeconds;
            if (b != null ? length <= MaxIntervalSeconds || MovedAcross(a, b) : length <= NoDataSeconds)
                return;
            var start = a.Time > from ? a.Time : from;
            var stop = end < until ? end : until;
            if (stop > start)
                spans.Add(new SilentSpan(a.MachineId, start, stop, b ?? a));
        }

        foreach (var id in machines.Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var mine = rows.Where(r => string.Equals(r.MachineId, id, StringComparison.OrdinalIgnoreCase)).OrderBy(r => r.Time).ToList();
            var edge = edges.GetValueOrDefault(id);
            var prev = edge?.Prev;
            var next = edge?.Next;
            if (mine.Count == 0)
            {
                // No snapshot in the range: silent all through it, if the line
                // ever wrote one before (a line never connected gets nothing).
                if (prev != null)
                    Add(prev, next);
                continue;
            }
            var first = mine.First(r => r.PrevTime == null).Point;
            if (prev != null)
                Add(prev, first);
            foreach (var r in mine.Where(r => r.PrevTime is { } t && (r.Time - t).TotalSeconds > MaxIntervalSeconds))
                Add(new SilencePoint { MachineId = id, Time = r.PrevTime!.Value, Production = r.PrevProduction ?? "", Total = r.PrevTotal ?? 0 }, r.Point);
            Add(mine.Last(r => r.NextTime == null).Point, next);
        }
        return spans;
    }

    // The silences of the range as stopped bucket parts (planned breaks and
    // the planned stops of Planification deducted, as for any stop), merged
    // into the parts the bucket query returned.
    private async Task AddSilenceAsync(IDbConnection connection, RawBuckets raw, IReadOnlyList<string> machines, BucketSize size,
        DateTime from, DateTime to, IReadOnlyList<(string MachineId, DateTime Start, DateTime End)> planned)
    {
        var spans = await SilentSpansAsync(connection, machines, from, to);
        if (spans.Count == 0)
            return;

        var codes = spans.Select(s => (s.Owner.Article ?? "").Trim()).Where(c => c.Length > 0).Distinct().ToList();
        var products = codes.Count == 0
            ? new Dictionary<string, (string? Name, double Rate)>()
            : (await connection.QueryAsync<(string Code, string? Name, double Rate)>(
                    $"SELECT Code, ProductName AS Name, CAST(COALESCE(NominalRatePerMinute, 0) AS {Dialect.For(_connectionFactory.Provider).Float}) AS Rate FROM Products WHERE Code IN @codes",
                    new { codes }))
                .GroupBy(p => p.Code.Trim())
                .ToDictionary(g => g.Key, g => (g.First().Name, g.First().Rate));

        var breaks = BreakSchedule.DayWindows(_settings.PlannedBreaks);
        var parts = raw.Parts.ToDictionary(p => (p.MachineId, p.StartTime, p.ProductionId, p.TargetNetWeight));
        foreach (var span in spans)
        {
            var windows = MergedWindows(planned.Where(w => string.Equals(w.MachineId.Trim(), span.MachineId, StringComparison.OrdinalIgnoreCase)));
            for (var start = span.Start; start < span.End;)
            {
                var bucket = size == BucketSize.Hour ? start.Date.AddHours(start.Hour) : start.Date;
                var next = size == BucketSize.Hour ? bucket.AddHours(1) : bucket.AddDays(1);
                var end = next < span.End ? next : span.End;
                var minutes = (end - start).TotalMinutes;
                var plannedMinutes = BreakSchedule.OverlapMinutes(breaks, start, end)
                    + BreakSchedule.Outside(breaks, start, end).Sum(piece => windows.Sum(w => Overlap(piece.Start, piece.End, w.Start, w.End)));
                if (plannedMinutes > minutes)
                    plannedMinutes = minutes;

                var owner = span.Owner;
                var key = (span.MachineId, bucket, owner.Production, owner.Target ?? 0);
                if (!parts.TryGetValue(key, out var part))
                {
                    var code = (owner.Article ?? "").Trim();
                    var product = products.GetValueOrDefault(code);
                    part = new BucketPartRow
                    {
                        MachineId = span.MachineId,
                        StartTime = bucket,
                        ProductionId = owner.Production,
                        ProductCode = code,
                        ProductName = product.Name,
                        ArticleRate = product.Rate,
                        TargetNetWeight = owner.Target ?? 0,
                    };
                    parts[key] = part;
                    raw.Parts.Add(part);
                }
                part.ObservedMinutes += minutes;
                part.PlannedStopMinutes += plannedMinutes;
                start = end;
            }
        }
    }

    private static List<(DateTime Start, DateTime End)> MergedWindows(IEnumerable<(string MachineId, DateTime Start, DateTime End)> windows)
    {
        var merged = new List<(DateTime Start, DateTime End)>();
        foreach (var (_, s, e) in windows.Where(w => w.End > w.Start).OrderBy(w => w.Start))
        {
            if (merged.Count > 0 && s <= merged[^1].End)
                merged[^1] = (merged[^1].Start, e > merged[^1].End ? e : merged[^1].End);
            else
                merged.Add((s, e));
        }
        return merged;
    }

    private static double Overlap(DateTime s1, DateTime e1, DateTime s2, DateTime e2)
    {
        var s = s1 > s2 ? s1 : s2;
        var e = e1 < e2 ? e1 : e2;
        return e > s ? (e - s).TotalMinutes : 0;
    }

    // The silences of one stored day, for its fingerprint: a line coming back
    // later can turn its silence into bags made at an unknown time.
    private async Task<Dictionary<string, string>> SilenceMarksAsync(IReadOnlyList<string> machines, DateTime from, DateTime to)
    {
        using var connection = _connectionFactory.CreateConnection();
        return (await SilentSpansAsync(connection, machines, from, to))
            .GroupBy(s => s.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => string.Join(",", g.OrderBy(s => s.Start)
                .Select(s => $"{s.Start:yyyyMMddHHmmss}-{s.End:yyyyMMddHHmmss}-{s.Owner.Production}")), StringComparer.OrdinalIgnoreCase);
    }
}
