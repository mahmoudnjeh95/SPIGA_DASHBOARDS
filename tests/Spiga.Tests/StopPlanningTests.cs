using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// Maintenance > Planification des arrêts: the faults found by the audit of
// December 2026 (M1, M2, M6, M22, M23), so that they do not come back.
public class StopPlanningTests
{
    private static readonly DateTime Thursday = new(2026, 11, 19, 10, 0, 0);

    // M1: the browser's time field gives "02:15:00".
    [Theory]
    [InlineData("02:15:00", 2, 15)]
    [InlineData("09:30:45", 9, 30)]
    [InlineData("09:30:45.120", 9, 30)]
    [InlineData("14h30", 14, 30)]
    [InlineData("6", 6, 0)]
    public void A_time_with_seconds_is_a_time(string text, int hour, int minute)
        => Assert.Equal(Thursday.Date.AddHours(hour).AddMinutes(minute), PlanningBoard.At(Thursday, text));

    [Theory]
    [InlineData("09:30:75")]
    [InlineData("09::10")]
    [InlineData("09:30:10:10")]
    [InlineData("24:00:00")]
    [InlineData("")]
    public void What_is_not_a_time_is_refused(string text) => Assert.Null(PlanningBoard.At(Thursday, text));
}
