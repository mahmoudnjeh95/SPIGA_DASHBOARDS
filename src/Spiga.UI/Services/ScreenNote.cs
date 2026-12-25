namespace Spiga.UI.Services;

// The note of the screens on a TV: two lines at the bottom, read from afar. A
// longer one is cut between words into parts shown one after the other, so
// that nothing of it is ever hidden.
public static class ScreenNote
{
    public const int MaxLength = 1000;
    // What two lines hold at the size of the TV (spiga-tv.css .dk-note p).
    public const int LineLength = 90;
    public const int LinesPerPage = 2;

    public static IReadOnlyList<string> Pages(string? note)
    {
        var lines = new List<string>();
        foreach (var typed in (note ?? "").Trim().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var line = "";
            foreach (var word in typed.Split(' ', StringSplitOptions.RemoveEmptyEntries).SelectMany(w => w.Chunk(LineLength).Select(c => new string(c))))
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > LineLength)
                {
                    lines.Add(line);
                    line = "";
                }
                line = line.Length == 0 ? word : line + " " + word;
            }
            lines.Add(line);
        }
        return lines.Count == 0 ? new[] { "" } : lines.Chunk(LinesPerPage).Select(p => string.Join("\n", p)).ToList();
    }
}
