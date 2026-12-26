using System.Data;
using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Data;

// The production database as the web site reads it: the local copy
// (StatsLiveCopy) while it is up to date, the Stiavelli PC otherwise.
// Reads only: whatever writes in stats (PCs still on 2.0, PlantDataLocation)
// or looks at that server itself (backup alert) goes through OriginalOf.
public sealed class StatsLiveConnectionFactory(IDbConnectionFactory original, IDbConnectionFactory copy, StatsLiveStatus status, bool readCopy)
    : IDbConnectionFactory
{
    public DatabaseProvider Provider => original.Provider;

    public bool ReadsCopy => readCopy && status.IsUsable;

    public IDbConnection CreateConnection() => (ReadsCopy ? copy : original).CreateConnection();

    public void ResetPool()
    {
        original.ResetPool();
        copy.ResetPool();
    }

    public static IDbConnectionFactory OriginalOf(IDbConnectionFactory factory)
        => factory is StatsLiveConnectionFactory live ? live.Original : factory;

    private IDbConnectionFactory Original => original;
}

// What the last pass of the copy found.
public sealed class StatsLiveStatus(TimeProvider clock)
{
    // Two or three passes missed: the copy is behind.
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    // No pass finished, not even a failed one, for this long: the copier has
    // stopped, and what it last said is worth nothing.
    private static readonly TimeSpan MaxSilence = TimeSpan.FromMinutes(5);

    // « Sans données » compares the time of a snapshot (clock of the Stiavelli
    // PC) with the clock of the server read: they must agree.
    public static readonly TimeSpan MaxClockGap = TimeSpan.FromSeconds(30);

    private sealed record State(bool Ready, bool SourceDown, long? CopiedAt, TimeSpan ClockGap, long ReportedAt, string? Error);

    private volatile State? _state;

    // The Stiavelli PC does not answer: the copy is all there is, however old
    // (the screens show the time of the last data, as for a silent machine).
    public bool IsUsable
        => _state is { Ready: true } s
           && clock.GetElapsedTime(s.ReportedAt) < MaxSilence
           && (s.SourceDown || s.CopiedAt is { } at && clock.GetElapsedTime(at) < MaxAge && s.ClockGap.Duration() <= MaxClockGap);

    public bool SourceDown => _state?.SourceDown ?? false;

    public string? Error => _state?.Error;

    public TimeSpan ClockGap => _state?.ClockGap ?? TimeSpan.Zero;

    internal void Copied(TimeSpan clockGap)
    {
        var now = clock.GetTimestamp();
        _state = new State(true, false, now, clockGap, now, null);
    }

    internal void Failed(bool ready, bool sourceDown, string error)
        => _state = new State(ready, sourceDown, _state?.CopiedAt, _state?.ClockGap ?? TimeSpan.Zero, clock.GetTimestamp(), error);
}
