using System.Globalization;
using System.Text.RegularExpressions;

namespace Spiga.UI.Components;

// The vertical scale of a SpigaChart: round steps, from the values drawn.
public static partial class ChartScale
{
    // 5 to 7 ticks, unless min and max are both given (then exactly 4 steps
    // between them). The top follows the highest value however small it is: a
    // rate of 0,02 % drawn on a scale up to 1 % would be an empty chart.
    public static (double Min, double Max, double Interval) Of(IReadOnlyCollection<double> values, double? min, double? max, bool integer)
    {
        var highest = values.DefaultIfEmpty(0).Max();
        var lo = min ?? Math.Min(0, values.DefaultIfEmpty(0).Min());
        var hi = max ?? (highest > lo ? highest + (highest - lo) * 0.1 : lo + 1);
        if (integer && max == null)
            hi = Math.Max(hi, lo + 1);
        if (hi <= lo)
            hi = lo + 1;
        if (min != null && max != null)
            return (lo, hi, (hi - lo) / 4);
        var raw = (hi - lo) / 5;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = new[] { 1, 2, 2.5, 5, 10 }.Select(k => k * mag).First(k => k >= raw * 0.999);
        if (integer)
            step = Math.Max(1, Math.Ceiling(step));
        if (min == null)
            lo = Math.Floor(lo / step + 1e-9) * step;
        if (max == null)
            hi = lo + Math.Max(1, Math.Ceiling((hi - lo) / step - 1e-9)) * step;
        else
            step = (hi - lo) / Math.Max(1, Math.Round((hi - lo) / step));
        // Twelve significant places after the size of the step, not a fixed
        // number of decimals (0,000004 kg is still a value).
        var digits = Math.Clamp(6 - (int)Math.Floor(Math.Log10(step)), 0, 15);
        return (Math.Round(lo, digits), Math.Round(hi, digits), step);
    }

    // The text of each tick, in the chart's own format; when that format is
    // too coarse for the step (« 0,0 % » five times), with the decimals it needs.
    public static List<string> Ticks(double min, double max, double step, Func<double, string> format)
    {
        var at = new List<double>();
        for (var i = 0; min + i * step <= max + step / 1000 && i < 100; i++)
            at.Add(min + i * step);
        var texts = at.Select(format).ToList();
        if (texts.Distinct().Count() == texts.Count)
            return texts;
        var decimals = Math.Clamp((int)Math.Ceiling(-Math.Log10(step)) + 1, 0, 9);
        var pattern = "#,0." + new string('#', decimals);
        return at.Select(t => Number().Replace(format(t), t.ToString(pattern, CultureInfo.GetCultureInfo("fr-FR")), 1)).ToList();
    }

    // The figure of a formatted value, its unit left as it is.
    [GeneratedRegex(@"[-+\u2212]?\d[\d\s]*(?:,\d+)?(?<!\s)")]
    private static partial Regex Number();
}
