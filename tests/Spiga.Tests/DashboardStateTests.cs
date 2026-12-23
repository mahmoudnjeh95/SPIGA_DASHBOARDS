using Spiga.UI.Services;
using SpigaDashboards.App.Models;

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
}
