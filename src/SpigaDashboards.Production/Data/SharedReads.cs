using System.Collections.Concurrent;

namespace SpigaDashboards.App.Data;

// Reads of the day in progress, shared by every screen and account for a few
// seconds: those asking for the same thing together wait for one query
// instead of each sending theirs to the production server. The values are
// shared too: their readers never change them.
internal sealed class SharedReads<T>(TimeSpan keepFor)
{
    private sealed class Entry
    {
        private readonly Lazy<Task<T>> _read;
        private long _endedAt = -1;

        // On the thread pool, not on the asking session's Blazor context: the
        // others must not wait behind that session's work.
        public Entry(Func<Task<T>> read) => _read = new(() => Task.Run(async () =>
        {
            var value = await read();
            Volatile.Write(ref _endedAt, Environment.TickCount64);
            return value;
        }));

        public Task<T> Value => _read.Value;

        // Counted from the end of the read, and never over while it runs: with
        // a slow server, a second query would only make it slower.
        public bool IsOver(TimeSpan keepFor)
            => Volatile.Read(ref _endedAt) is >= 0 and var ended && Environment.TickCount64 - ended >= keepFor.TotalMilliseconds;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public async Task<T> GetAsync(string key, Func<Task<T>> read)
    {
        foreach (var old in _entries.Where(e => e.Value.IsOver(keepFor)))
            _entries.TryRemove(old);
        var entry = _entries.GetOrAdd(key, _ => new Entry(read));
        try
        {
            return await entry.Value;
        }
        catch
        {
            // A failure is never kept: the next one asks the server again.
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            throw;
        }
    }

    // A read under way still answers those waiting for it, nobody else.
    public void Clear() => _entries.Clear();
}
