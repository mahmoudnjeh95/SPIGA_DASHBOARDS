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

    [Theory]
    [InlineData(45, "45 min")]
    [InlineData(13695, "228 h 15")]
    [InlineData(17305 * 60 + 48, "17\u202F305 h 48")]
    public void Hours_are_written_one_way(int minutes, string text)
        // The no-break space between thousands depends on the Windows version
        // (U+00A0 on Server 2019, U+202F with ICU): both read the same.
        => Assert.Equal(text, Overtime.Hours(minutes).Replace('\u00A0', '\u202F'));

    // The gap between the screen (every sheet) and the payroll file
    // (validated sheets).
    [Fact]
    public void The_overtime_of_sheets_not_validated_is_known()
    {
        AttendanceSheet Sheet(int day, SheetStatus status, int extra)
        {
            var s = new AttendanceSheet { Id = day, ProductionDate = Day.AddDays(day), ShiftId = 1, Team = "Equipe B", Status = status };
            s.Lines.Add(new AttendanceLine { EmployeeId = 1, FullName = "TRIKI Faez", HomeTeam = "Equipe B", Status = LineStatus.Present, EntryAt = s.Start, ExitAt = s.End.AddMinutes(extra) });
            return s;
        }
        var sheets = new[] { Sheet(1, SheetStatus.Validee, 60), Sheet(2, SheetStatus.Brouillon, 205) };
        var book = new OvertimeBook(Day, sheets, Array.Empty<OvertimeDecision>(), 0, new FakePlant());
        Assert.Equal(265, book.MonthMinutes(1));
        Assert.Equal(205, book.UnvalidatedMinutes()[1]);
        var paid = PresenceCalendar.Entries(sheets.Where(s => s.Status == SheetStatus.Validee).ToList(), new FakePlant()).Sum(e => e.OvertimeMinutes);
        Assert.Equal(paid, book.MonthMinutes(1) - book.UnvalidatedMinutes()[1]);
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
