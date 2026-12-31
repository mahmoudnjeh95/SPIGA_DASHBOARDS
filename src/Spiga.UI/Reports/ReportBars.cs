using SkiaSharp;

namespace SpigaDashboards.App.Services;

// Horizontal bars of the exported report (machines, teams, causes of stops):
// one line per name, so that twelve machines keep their names readable, and
// a target of its own for each. Drawn at several times its size: sharp on paper.
public static class ReportBars
{
    // One colour of the bars, stacked in order. A single one needs no legend.
    public sealed record Part(string Name, SKColor Color, IReadOnlyList<double> Values);

    private const float NameSize = 13, ValueSize = 13, LegendSize = 13;
    private static readonly SKColor TargetColor = new(0x15, 0x80, 0x3D);

    // texts: printed at the end of each bar. targets: a mark across the bar.
    public static byte[]? Render(IReadOnlyList<string> names, IReadOnlyList<Part> parts, IReadOnlyList<string> texts,
        int width, int height, int scale, IReadOnlyList<double>? targets = null, string targetName = "")
    {
        if (names.Count == 0 || parts.All(p => p.Values.All(v => v <= 0)))
            return null;
        using var typeface = SKTypeface.FromFamilyName("Arial") ?? SKTypeface.Default;
        using var bitmap = new SKBitmap(width * scale, height * scale);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Scale(scale);
        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var text = new SKPaint { IsAntialias = true, Typeface = typeface, Color = new SKColor(0x1B, 0x1F, 0x26) };

        float top = 4;
        if (parts.Count > 1 || targets != null)
        {
            text.TextSize = LegendSize;
            float x = 4;
            foreach (var p in parts)
            {
                fill.Color = p.Color;
                canvas.DrawRect(x, 5, 11, 11, fill);
                canvas.DrawText(p.Name, x + 16, 15, text);
                x += 16 + text.MeasureText(p.Name) + 18;
            }
            if (targets != null)
            {
                fill.Color = TargetColor;
                canvas.DrawRect(x + 4, 3, 3, 15, fill);
                canvas.DrawText(targetName, x + 13, 15, text);
            }
            top = 26;
        }

        var row = Math.Min(34, (height - top - 2) / names.Count);
        var size = Math.Min(NameSize, row * 0.8f);
        text.TextSize = size;
        var nameWidth = Math.Min(width * 0.36f, names.Max(n => text.MeasureText(n)));
        text.TextSize = Math.Min(ValueSize, size);
        var textWidth = texts.Max(t => text.MeasureText(t));
        var left = nameWidth + 12;
        var room = width - left - textWidth - 12;
        var totals = names.Select((_, i) => parts.Sum(p => Math.Max(0, p.Values[i]))).ToList();
        var max = Math.Max(totals.Max(), targets is { Count: > 0 } ? targets.Max() : 0);
        for (var i = 0; i < names.Count; i++)
        {
            var y = top + i * row;
            var (barTop, barHeight) = (y + row * 0.15f, row * 0.7f);
            var baseline = y + row / 2 + size * 0.36f;
            text.TextSize = size;
            canvas.DrawText(Fit(names[i], nameWidth, text), 4, baseline, text);
            var x = left;
            foreach (var p in parts)
            {
                var length = (float)(Math.Max(0, p.Values[i]) / max * room);
                fill.Color = p.Color;
                canvas.DrawRect(x, barTop, length, barHeight, fill);
                x += length;
            }
            var end = x;
            if (targets != null && targets[i] > 0)
            {
                var mark = left + (float)(targets[i] / max * room);
                fill.Color = TargetColor;
                canvas.DrawRect(mark - 1.5f, y + row * 0.04f, 3, row * 0.92f, fill);
                // The value after the mark, never under it.
                if (mark + 2 > end - 2 && mark < end + textWidth + 8)
                    end = mark + 2;
            }
            text.TextSize = Math.Min(ValueSize, size);
            canvas.DrawText(texts[i], end + 5, baseline, text);
        }
        canvas.Flush();
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string Fit(string name, float width, SKPaint paint)
    {
        if (paint.MeasureText(name) <= width + 0.5f)
            return name;
        while (name.Length > 1 && paint.MeasureText(name + "…") > width)
            name = name[..^1];
        return name + "…";
    }
}
