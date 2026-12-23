using ClosedXML.Excel;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;
using Spiga.UI.Services;

namespace Spiga.Tests;

public class WasteExportTests
{
    private static readonly DateTime Day = new(2026, 11, 17);
    private static readonly string View = Perm.View(Modules.Dechets);

    private static Actor With(params (string[] Perms, DataScope Scope)[] grants)
        => new(new AppUser { Id = 9, Login = "u", DisplayName = "U" }, grants.Select((g, i) => new Actor.Grant(
            new Role { Id = i + 1, Name = "R" + i, Permissions = new PermissionSet(g.Perms) }, new RoleAssignment { RoleId = i + 1, Scope = g.Scope })).ToList());

    private static WasteReport Report(params WasteEntry[] entries)
    {
        var g = new WasteGroup("k", "Total", null, 12.125, 0, 1000, entries.Length, 1, 1);
        return new WasteReport
        {
            Filter = new WasteFilter(Day, Day.AddDays(1)), Total = g, Entries = entries.ToList(), Days = { g }, Machines = { g },
        };
    }

    private static readonly WasteEntry Entry = new()
    {
        Id = 7, MachineId = "PC01", Sector = Sectors.PateCourte, ProductionDate = Day, ShiftId = 1, Team = "Equipe B", Quantity = 12.125,
        Reason = "Réglage machine", Comment = "=1+1", CreatedBy = "oper.b", Status = WasteStatus.Renvoyee,
    };

    [Fact]
    public void The_export_right_must_cover_what_the_page_shows()
    {
        var pc = TestApp.Sector(Sectors.PateCourte);
        Assert.True(WasteExport.Allowed(With((new[] { View, WasteExport.Permission }, DataScope.Everything))));
        Assert.True(WasteExport.Allowed(With((new[] { View, WasteExport.Permission }, pc))));
        Assert.False(WasteExport.Allowed(With((new[] { View }, DataScope.Everything))));
        var narrower = With((new[] { View }, DataScope.Everything), (new[] { WasteExport.Permission }, pc));
        Assert.False(WasteExport.Allowed(narrower));
        Assert.Throws<AccessDeniedException>(() => WasteExport.Build(narrower, Report(Entry), "", "", id => id, Day, pdf: false));
    }

    [Fact]
    public void Excel_holds_every_entry_to_the_gram_with_the_words_of_the_screen()
    {
        var actor = With((new[] { View, WasteExport.Permission }, DataScope.Everything));
        var (name, _, bytes) = WasteExport.Build(actor, Report(Entry), "Hier", "", _ => "Peseuse 1", Day, pdf: false);
        Assert.Equal("dechets_20261117_20261117.xlsx", name);
        using var book = new XLWorkbook(new MemoryStream(bytes));
        var row = book.Worksheet("Saisies").Row(2);
        Assert.Equal("Peseuse 1", row.Cell(6).GetString());
        Assert.Equal(12.125, row.Cell(7).GetDouble());
        Assert.False(row.Cell(9).HasFormula); // a typed "=..." stays a text
        Assert.Equal("Renvoyée", row.Cell(10).GetString());
        Assert.Throws<RuleViolationException>(() => WasteExport.Build(actor, Report(), "", "", id => id, Day, pdf: false));
    }

    [Fact]
    public void Product_rate_is_counted_on_the_production_of_its_own_sectors()
    {
        var g = new WasteGroup("k", "Total", null, 10, 100, 9900, 2, 0, 0);
        Assert.Equal(1, g.ProductPercent!.Value, 6);
        Assert.Equal(10, (g with { ProductBaseKg = 900 }).ProductPercent!.Value, 6);
        Assert.Null((g with { ProductBaseKg = 0 }).ProductPercent);
        Assert.Null(g.Open);
        Assert.Equal("2", g.EntriesText);
    }

    [Fact]
    public void Off_duty_team_is_told_its_next_poste()
    {
        // The team works the night poste two days later.
        var next = PosteBoard.NextPoste(Day, 2, (d, s) => d == Day.AddDays(2) && s == 3 || d == Day && s == 1);
        Assert.Equal((Day.AddDays(2), 3), next);
        Assert.Equal((Day, 3), PosteBoard.NextPoste(Day, 2, (_, _) => true));
        Assert.Null(PosteBoard.NextPoste(Day, 2, (_, _) => false));
    }
}
