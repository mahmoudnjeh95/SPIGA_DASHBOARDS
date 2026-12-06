using System.Text;
using Spiga.Core.Staff;
using Spiga.UI.Services;

namespace Spiga.Tests;

// The presence CSV exports are opened in Excel by payroll and HR staff.
// Names and team labels come from user input, so the files must stay
// well formed and must never carry a formula Excel would run.
public class CsvExportTests
{
    private static PresenceEvent Event(string fullName, string team = "Equipe A", string? coveredBy = null) => new(
        new DateTime(2026, 11, 16), 1, team, 7, fullName, StaffFunction.Conducteur,
        PresenceEventKind.Retard, null, new DateTime(2026, 11, 16, 6, 0, 0), new DateTime(2026, 11, 16, 6, 25, 0),
        new[] { "PC01" }, 25, 120, ImpactKind.AvecImpact, coveredBy, 12.5);

    private static string Text(byte[] bytes)
    {
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "UTF-8 BOM expected so Excel reads the accents");
        return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
    }

    // A minimal RFC 4180 reader with ';' as separator.
    private static List<List<string>> Parse(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == ';') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r') { }
            else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new List<string>(); }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    [Fact]
    public void Events_csv_has_bom_header_and_one_row_per_event()
    {
        var rows = Parse(Text(PresenceReport.EventsCsv(new[] { Event("Ali Ben Salah"), Event("Sana Trabelsi") }, names: true)));
        Assert.Equal(3, rows.Count);
        Assert.Equal(16, rows[0].Count);
        Assert.All(rows, r => Assert.Equal(16, r.Count));
        Assert.Equal("Ali Ben Salah", rows[1][3]);
        Assert.Equal("16/11/2026", rows[1][0]);
    }

    [Theory]
    [InlineData("Ben Ali; Mohamed")]
    [InlineData("Mohamed \"Hamma\" Ben Ali")]
    [InlineData("Ligne1\nLigne2")]
    public void Events_csv_keeps_separators_quotes_and_newlines_inside_a_cell(string name)
    {
        var rows = Parse(Text(PresenceReport.EventsCsv(new[] { Event(name) }, names: true)));
        Assert.Equal(2, rows.Count);
        Assert.Equal(16, rows[1].Count);
        Assert.Equal(name, rows[1][3]);
    }

    [Fact]
    public void Events_csv_hides_names_when_not_allowed()
    {
        var text = Text(PresenceReport.EventsCsv(new[] { Event("Secret Person", coveredBy: "Other Person") }, names: false));
        Assert.DoesNotContain("Secret Person", text);
        Assert.DoesNotContain("Other Person", text);
    }

    [Fact]
    public void Events_csv_uses_machine_display_names()
    {
        var rows = Parse(Text(PresenceReport.EventsCsv(new[] { Event("A B") }, names: true, m => m == "PC01" ? "Conditionneuse 1" : m)));
        Assert.Equal("Conditionneuse 1", rows[1][10]);
    }

    public static IEnumerable<object[]> Formulas => new[]
    {
        new object[] { "=HYPERLINK(\"http://evil.example\",\"Cliquer\")" },
        new object[] { "@SUM(1+1)*cmd|' /C calc'!A0" },
        new object[] { "+1+cmd|' /C calc'!A0" },
        new object[] { "-2+3" },
        new object[] { "\t=1+1" },
    };

    [Theory]
    [MemberData(nameof(Formulas))]
    public void Events_csv_neutralises_formula_cells(string hostile)
    {
        var rows = Parse(Text(PresenceReport.EventsCsv(new[] { Event(hostile, team: hostile, coveredBy: hostile) }, names: true)));
        foreach (var cell in rows.Skip(1).SelectMany(r => r))
            Assert.False(cell.TrimStart().Length > 0 && "=+-@".Contains(cell.TrimStart()[0]), $"Cell would be run as a formula: {cell}");
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("+33 6 00", "'+33 6 00")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("\t=1", "'\t=1")]
    [InlineData("-2", "-2")]
    [InlineData("-1,5", "-1,5")]
    [InlineData("Ali", "Ali")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("l1\nl2", "\"l1\nl2\"")]
    [InlineData("l1\rl2", "\"l1\rl2\"")]
    [InlineData("=A1;B1", "\"'=A1;B1\"")]
    public void A_cell_is_neutralised_and_quoted_as_needed(string? value, string expected)
        => Assert.Equal(expected, CsvCell.Escape(value));
}
