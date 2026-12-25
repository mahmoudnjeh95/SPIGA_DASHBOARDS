using System.Globalization;
using System.Text;
using Spiga.Core.Plant;
using Spiga.Core.Staff;
using Spiga.UI.Services;
using Xunit;

namespace Spiga.Tests;

// The payroll file must give the overtime the screens give: Heures
// supplémentaires (OvertimeBook) and the calendar (PresenceCalendar). The test
// plant: Matin = Equipe B, Après-midi and Nuit = Equipe A, Equipe C at rest.
public class PayrollExportTests
{
    private static readonly DateTime Day = new(2026, 12, 7);

    private static AttendanceSheet Sheet(long id, DateTime date, int shift, string team, params AttendanceLine[] lines)
    {
        var s = new AttendanceSheet { Id = id, ProductionDate = date, ShiftId = shift, Team = team, Status = SheetStatus.Validee };
        foreach (var l in lines)
        {
            l.IsRenfort = l.HomeTeam != team;
            l.EntryAt ??= l.Status == LineStatus.Present ? s.Start : null;
            l.ExitAt ??= l.Status == LineStatus.Present ? s.End : null;
            s.Lines.Add(l);
        }
        return s;
    }

    private static AttendanceLine Line(int id, string home, DateTime? entry = null, DateTime? exit = null) => new()
    {
        EmployeeId = id, FullName = $"P{id}", Function = StaffFunction.Emballage, HomeTeam = home, Status = LineStatus.Present, EntryAt = entry, ExitAt = exit,
    };

    private static List<AttendanceSheet> Month() => new()
    {
        // 1: an hour before and two after. 2: his morning, then the afternoon. 3: at rest, comes in.
        Sheet(1, Day, 1, "Equipe B", Line(1, "Equipe B", Day.AddHours(5), Day.AddHours(16)), Line(2, "Equipe B")),
        Sheet(2, Day, 2, "Equipe A", Line(2, "Equipe B"), Line(3, "Equipe C"), Line(4, "Equipe A")),
        // 2: moved to the afternoon instead of his morning: no overtime.
        Sheet(3, Day.AddDays(1), 2, "Equipe A", Line(2, "Equipe B"), Line(4, "Equipe A", Day.AddDays(1).AddHours(14.5))),
    };

    private static Dictionary<string, double> Hours(byte[] csv, string column = "Heures supplémentaires")
    {
        var rows = Encoding.UTF8.GetString(csv).TrimStart('\uFEFF').Split('\n').Skip(1).Select(l => l.TrimEnd('\r').Split(';')).Where(c => c.Length > 1).ToList();
        var col = Array.IndexOf(rows[0], column);
        return rows.Skip(1).ToDictionary(c => c[0], c => double.Parse(c[col], CultureInfo.GetCultureInfo("fr-FR")));
    }

    [Fact]
    public void The_file_and_the_screens_give_the_same_overtime()
    {
        var sheets = Month();
        var file = Hours(PresenceReport.PayrollCsv(sheets, Array.Empty<PresenceEvent>(), new FakePlant(), Day, Day.AddDays(1)));
        Assert.Equal(new Dictionary<string, double> { ["P1"] = 3, ["P2"] = 8, ["P3"] = 8, ["P4"] = 0 }, file);

        var book = new OvertimeBook(Day, sheets, Array.Empty<OvertimeDecision>(), 0, new FakePlant());
        foreach (var id in new[] { 1, 2, 3, 4 })
            Assert.Equal(book.MonthMinutes(id) / 60.0, file[$"P{id}"]);
        Assert.Equal(PresenceCalendar.Entries(sheets, new FakePlant()).Sum(e => e.OvertimeMinutes) / 60, file.Values.Sum());
    }

    [Fact]
    public void A_team_file_holds_its_people_with_all_their_postes()
    {
        var sheets = Month();
        byte[] Of(string? team) => PresenceReport.PayrollCsv(sheets, Array.Empty<PresenceEvent>(), new FakePlant(), Day, Day.AddDays(1), team);
        var b = Hours(Of("Equipe B"));
        Assert.Equal(new[] { "P1", "P2" }, b.Keys.Order());
        Assert.Equal(8, b["P2"]);
        Assert.Equal(24, Hours(Of("Equipe B"), "Heures travaillées")["P2"]);
        // The team files add up to the file of everybody.
        Assert.Equal(Hours(Of(null)).Values.Sum(), new[] { "Equipe A", "Equipe B", "Equipe C" }.Sum(t => Hours(Of(t)).Values.Sum()));
    }
}
