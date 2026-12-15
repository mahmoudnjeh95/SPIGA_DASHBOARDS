namespace SpigaDashboards.App.Models;

// The right target someone chose for a machine set on a target that is not
// in Paramètres › Cadences: what it sent (ReceivedTarget) from StartAt until
// its target changed (EndAt, null = still running) counts as ChosenTarget.
// ByWeight: the target is in the list but the packs weigh something else from
// StartAt to EndAt; the application writes it, undecided until someone chooses.
// Kept in the application database; the machine itself is not changed.
public sealed class TargetChoice
{
    public long Id { get; set; }
    public string MachineId { get; set; } = "";
    public double ReceivedTarget { get; set; }
    public double ChosenTarget { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime? EndAt { get; set; }
    public string ChosenBy { get; set; } = "";
    public string ChosenByName { get; set; } = "";
    public DateTime ChosenAt { get; set; }
    public bool ByWeight { get; set; }
    public double? MeasuredWeight { get; set; }

    public bool Decided => ChosenAt != default;
    // Someone checked: the target the machine sent was the right one.
    public bool Confirmed => Decided && TargetRun.Same(ReceivedTarget, ChosenTarget);

    // Whether it covers part of [start, end] on this machine at this received target.
    public bool Covers(string machineId, double received, DateTime start, DateTime end)
        => string.Equals(MachineId, machineId, StringComparison.OrdinalIgnoreCase)
           && TargetRun.Same(ReceivedTarget, received)
           && StartAt <= end && start <= (EndAt ?? DateTime.MaxValue);

    // Same, up to the instant before EndAt (the periods of ByWeight follow
    // one another on the same target).
    public bool Overlaps(string machineId, double received, DateTime start, DateTime end)
        => Covers(machineId, received, start, end) && start < (EndAt ?? DateTime.MaxValue);
}

// A machine that produced at a target not in Paramètres › Cadences, nobody
// having chosen the right one yet: from Start until its target changed
// (End, null = still set on it). ByWeight: the target is in the list, but
// the packs weigh something else from Start to End.
public sealed record TargetRun(string MachineId, double Received, DateTime Start, DateTime? End)
{
    // What the packs weigh over its last day, as Stiavelli weighs them (full
    // bag); null = no trustworthy weight.
    public double? MeasuredWeight { get; init; }

    public bool ByWeight { get; init; }

    public bool Ongoing => End == null;

    // Stable from one reading to the next: the link of the alert.
    public string Key => FormattableString.Invariant($"{MachineId}-{Received:0.#}-{Start:yyyyMMddHHmmss}{(ByWeight ? "-p" : "")}");

    // Targets are whole grams; float columns may carry a rounding error.
    public static bool Same(double a, double b) => Math.Abs(a - b) < 0.5;
}
