namespace Spiga.Core.Staff;

// When a pointage draft saves itself: once the typing has paused, and never
// more than once a minute. Each save is a version of the sheet, with its
// lines in the history and in the audit log: one per click would bury them.
public static class DraftPace
{
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Least = TimeSpan.FromSeconds(1);

    // From the last change (now): firstChange, the oldest one not saved yet;
    // lastTry, the last save by itself, done or refused.
    public static TimeSpan Wait(DateTime now, DateTime firstChange, DateTime? lastTry)
    {
        var due = now + Pause;
        // Someone who never pauses is saved all the same.
        if (due > firstChange + Every)
            due = firstChange + Every;
        if (lastTry is { } last && due < last + Every)
            due = last + Every;
        // Never at once: the caller plans again from inside a try.
        return due > now + Least ? due - now : Least;
    }
}
