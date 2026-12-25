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

public class WasteFiguresTests
{
    [Theory]
    [InlineData(0.014, "0,14")]
    [InlineData(0.0042, "0,042")]
    [InlineData(0.25, "2,50")]
    [InlineData(1.55, "15,5")]
    [InlineData(15.35, "154")]
    [InlineData(0.0, "0,00")]
    public void Share_is_said_in_kg_per_tonne(double percent, string text)
        => Assert.Equal(text + "\u00A0kg/t", WastePercent.PerTonne(percent));

    [Fact]
    public void The_days_before_are_compared_by_rate_and_never_invented()
    {
        Assert.Equal("2,50\u00A0kg/t contre 2,00\u00A0kg/t (+25\u00A0%)", WastePrevious.Compare(0.25, 0.2));
        Assert.Equal("1,50\u00A0kg/t contre 2,00\u00A0kg/t (−25\u00A0%)", WastePrevious.Compare(0.15, 0.2));
        Assert.EndsWith("(stable)", WastePrevious.Compare(0.2, 0.2));
        Assert.DoesNotContain("(", WastePrevious.Compare(0.2, 0)); // no rise in % from nothing
        Assert.Null(WastePrevious.Compare(null, 0.2));
        Assert.Null(WastePrevious.Compare(0.2, null));
        var g = new WasteGroup("k", "t", null, 0, 0, 0, 0, 0, 0);
        Assert.Equal("la veille (16/11)", new WastePrevious(new(2026, 11, 16), new(2026, 11, 16), g).Label);
        Assert.Equal("les 7 jours précédents (04/11 au 10/11)", new WastePrevious(new(2026, 11, 4), new(2026, 11, 10), g).Label);
    }

    [Fact]
    public async Task Names_replace_logins_and_an_unknown_login_stays()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        var people = new PeopleNames(app.Users, app.Clock);
        Assert.Equal("admin", people.Of("admin"));
        await people.LoadAsync();
        Assert.Equal("Administrateur L2I", people.Of("ADMIN"));
        Assert.Equal("parti", people.Of("parti"));
        Assert.Equal("", people.Of(null));
    }

    [Fact]
    public async Task Own_machines_are_kept_per_account_and_empty_means_all()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var board = new PosteBoard(null!, app.WasteService, app.Clock, app.Settings);
        Assert.Empty(await board.OwnMachinesAsync(admin));
        await board.SetOwnMachinesAsync(admin, new[] { "CC01", "PL02" });
        Assert.Equal(new[] { "CC01", "PL02" }, await board.OwnMachinesAsync(admin));
        await board.SetOwnMachinesAsync(admin, Array.Empty<string>());
        Assert.Empty(await board.OwnMachinesAsync(admin));
    }
}
