using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// The dashboard's slides, Vue d'ensemble and Conditionnement say the same
// thing of the same machine.
public class DashboardStateTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 10, 0, 0);

    private static OngoingStop Stop(string? cause, bool noData) => new()
    {
        MachineId = "CC01", Start = Now.AddHours(-1), IsNoData = noData,
        Qualification = cause == null ? null : new StopQualification { MachineId = "CC01", CauseCode = cause },
    };

    public static IEnumerable<object?[]> Cases()
    {
        foreach (var connected in new[] { true, false })
        {
            yield return new object?[] { connected, connected, null, connected ? MachineRunState.Running : MachineRunState.NoData };
            yield return new object?[] { connected, false, null, connected ? MachineRunState.Stopped : MachineRunState.NoData };
            yield return new object?[] { connected, false, Stop(null, noData: true), MachineRunState.NoData };
            yield return new object?[] { connected, false, Stop(null, noData: false), MachineRunState.Stopped };
            yield return new object?[] { connected, false, Stop("MECA", noData: true), MachineRunState.Stopped };
            yield return new object?[] { connected, false, Stop("NOPLAN", noData: true), MachineRunState.Planned };
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_slides_and_the_screens_agree_on_the_state(bool connected, bool running, OngoingStop? stop, MachineRunState expected)
    {
        var header = new MachineHeader("CC01", "CC01", "Couscous", connected, running && stop == null, null, stop, null);
        Assert.Equal(expected, MachineStatus.Of(new MachineState(connected, running, Now, null), stop).State);
        Assert.Equal(expected == MachineRunState.Running, header.State == "is-run");
        Assert.Equal(expected == MachineRunState.Stopped, header.Stopped);
        Assert.Equal(expected == MachineRunState.Planned, header.Scheduled);
        Assert.Equal(expected == MachineRunState.NoData, header.Offline);
    }

    [Fact]
    public void Every_machine_of_a_slide_is_counted_once()
    {
        var headers = Cases().Select(c => new MachineHeader("CC01", "", "", (bool)c[0]!, (bool)c[1]! && c[2] == null, null, (OngoingStop?)c[2], null)).ToList();
        headers.Add(new MachineHeader("CC02", "", "", true, false, null, null, null) { BreakUntil = Now });
        // It produces in its planned slot: running, not both.
        headers.Add(new MachineHeader("CC03", "", "", true, true, SlotKind.PlannedStop, null, null) { LastData = Now });
        var counts = StateCounts.Of(headers);
        Assert.Equal(headers.Count, counts.Total);
        Assert.Equal((2, 1, Now), (counts.Running, counts.OnBreak, counts.LastData));
        Assert.Null(StateCounts.Of(Array.Empty<MachineHeader>()).LastData);
    }

    [Fact]
    public void A_machine_still_in_a_break_is_not_a_fault()
    {
        var status = MachineStatus.Of(new MachineState(true, false, Now, null) { BreakUntil = Now.AddMinutes(20) }, null);
        Assert.Equal(MachineRunState.Planned, status.State);
        Assert.Equal("pause · jusqu'à 10:20", status.Detail(Now));
    }

    [Fact]
    public void No_data_is_no_availability()
    {
        Assert.Null(PlantData.Availability(null));
        Assert.Null(PlantData.Availability(new KpiSummary()));
        Assert.Equal(80, PlantData.Availability(new KpiSummary { TotalBags = 10, AvailabilityPercent = 80, QualityPercent = 99 }));
    }

    [Fact]
    public void The_waste_tiles_count_what_is_to_validate_apart_from_what_was_returned()
    {
        var snap = new PlantSnapshot { PackagingPending = (7, 2), ProductPending = (0, 1) };
        Assert.Equal(" · 7 à valider · 2 renvoyées", snap.PackagingOpen);
        Assert.Equal(" · 1 renvoyée", snap.ProductOpen);
        Assert.Equal("", new PlantSnapshot().PackagingOpen);
    }

    private static readonly MaintenanceEvent Slot = new() { Kind = SlotKind.PlannedStop, Task = "Nettoyage" };

    // Whatever covers it, a machine says the same thing on every screen: no
    // data is never a stop to explain, a real stop without a cause always is.
    public static IEnumerable<object?[]> Words() => new[]
    {
        new object?[] { null, false, true, "SANS DONNÉES", "Aucun relevé de la machine", false },
        new object?[] { null, false, false, "EN ARRÊT", "Cause à définir", true },
        new object?[] { null, true, true, "ARRÊT PLANIFIÉ", "Nettoyage", false },
        new object?[] { null, true, false, "ARRÊT PLANIFIÉ", "Nettoyage", false },
        new object?[] { "MECA", false, true, "EN PANNE", StopCauses.Label("MECA"), false },
        new object?[] { "MECA", false, false, "EN PANNE", StopCauses.Label("MECA"), false },
    };

    [Theory]
    [MemberData(nameof(Words))]
    public void Only_a_real_stop_without_a_cause_asks_for_one(string? cause, bool slot, bool noData, string title, string text, bool needsCause)
    {
        var stop = new OngoingStop
        {
            Start = Now, IsNoData = noData, SilentSince = noData ? Now.AddMinutes(5) : null, Slot = slot ? Slot : null,
            Qualification = cause == null ? null : new StopQualification { CauseCode = cause },
        };
        Assert.Equal((title, text, needsCause), (stop.Title, stop.CauseText, stop.NeedsCause));
        // The date of the last snapshot without data, of the stop otherwise.
        Assert.Contains(title == "SANS DONNÉES" ? "10:05" : "10:00", stop.SinceText);
        Assert.Equal(title == "SANS DONNÉES", !stop.TickerText.StartsWith("Ligne à l'arrêt"));
        Assert.DoesNotContain(title == "SANS DONNÉES" ? "ause à définir" : "relevé", stop.BannerText);
    }

    private static List<LineSegment> Run(params (LineState State, int Minutes)[] parts)
    {
        var at = Now;
        return parts.Select(p => new LineSegment { State = p.State, StartTime = at, EndTime = at = at.AddMinutes(p.Minutes) }).ToList();
    }

    [Fact]
    public void A_stop_followed_by_a_short_silence_stays_a_stop()
    {
        const LineState stopped = LineState.Stopped, silent = LineState.NoData;
        Assert.Equal(Now, OngoingStopService.SilentSince(Run((silent, 30)), Now));
        Assert.Equal(Now.AddMinutes(4), OngoingStopService.SilentSince(Run((stopped, 4), (silent, 30)), Now));
        Assert.Null(OngoingStopService.SilentSince(Run((stopped, 40), (silent, 15)), Now));
        // Its snapshots are back and it stands still: a stop.
        Assert.Null(OngoingStopService.SilentSince(Run((silent, 60), (stopped, 5)), Now));
        // Begun before what was read: the part before counts too.
        Assert.Null(OngoingStopService.SilentSince(Run((stopped, 10), (silent, 60)), Now.AddDays(-1)));
        Assert.Equal(Now.AddDays(-1), OngoingStopService.SilentSince(Run((silent, 60)), Now.AddDays(-1)));
    }
}
