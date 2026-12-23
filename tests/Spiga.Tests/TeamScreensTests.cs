using System.Text;
using Spiga.Core.Staff;
using Spiga.UI.Services;
using Xunit;

namespace Spiga.Tests;

// Order of a day in the calendar, and the overtime file.
public class TeamScreensTests
{
    private static readonly DateTime Day = new(2026, 9, 1);

    [Fact]
    public void A_day_of_the_calendar_lists_the_absences_first()
    {
        var s = new AttendanceSheet { ProductionDate = Day, ShiftId = 1, Team = "Equipe B", Status = SheetStatus.Validee };
        AttendanceLine Line(int id, string name, AbsenceCode? absent, int lateMinutes = 0) => new()
        {
            EmployeeId = id, FullName = name, HomeTeam = "Equipe B", Status = absent == null ? LineStatus.Present : LineStatus.Absent, Absence = absent,
            EntryAt = absent == null ? s.Start.AddMinutes(lateMinutes) : null, ExitAt = absent == null ? s.End : null,
        };
        s.Lines.AddRange(new[] { Line(1, "Alpha", null), Line(2, "Bravo", null, 30), Line(3, "Zoulou", AbsenceCode.A), Line(4, "Yankee", AbsenceCode.AT), Line(5, "Xavier", AbsenceCode.M) });
        var entries = PresenceCalendar.Entries(new[] { s }, new FakePlant());
        Assert.Equal(new[] { "Yankee", "Xavier", "Zoulou", "Bravo", "Alpha" }, PresenceCalendar.Sorted(entries).Select(e => e.Line.FullName));
    }

    [Fact]
    public void The_overtime_file_has_the_hours_of_the_screen()
    {
        var row = new OvertimeRow(new Employee { Id = 1, FullName = "TRIKI Faez", IsActive = true }, null, 1230,
            new Dictionary<DateTime, int> { [Day] = 1230 }, new OvertimeState(1230, 1200, null, null));
        var lines = Encoding.UTF8.GetString(OvertimeCsv.Of(new[] { row }, Day, 20)).Split('\n').Select(l => l.Trim('\r', '\uFEFF')).ToArray();
        Assert.Equal("Heures supplémentaires, septembre 2026, limite 20 h par personne", lines[0]);
        Assert.StartsWith("TRIKI Faez;;;20,5;1;Interdit · limite atteinte;", lines[2]);
    }
}
