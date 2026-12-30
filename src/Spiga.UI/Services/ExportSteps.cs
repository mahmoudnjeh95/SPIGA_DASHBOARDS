namespace Spiga.UI.Services;

// How far a file being built is, 0 to 100, each step forward said once.
public sealed class ExportSteps(IProgress<int>? progress)
{
    private int _said = -1;

    public void At(int percent)
    {
        if (percent > _said)
            progress?.Report(_said = percent);
    }

    // The rows as they are written, from one percent to another.
    public IEnumerable<T> Over<T>(IReadOnlyCollection<T> rows, int from, int to)
    {
        var done = 0;
        foreach (var row in rows)
        {
            yield return row;
            At(from + (int)((long)(to - from) * ++done / rows.Count));
        }
    }
}
