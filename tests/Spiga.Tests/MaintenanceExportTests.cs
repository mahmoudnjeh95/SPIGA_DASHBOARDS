using ClosedXML.Excel;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// Excel and PDF of Statistiques and Planification des arrêts: what the
// screen shows, for those who may export it.
public class MaintenanceExportTests
{
    private static StopQualification Stop(DateTime start, string team, string cause, string component, string machine = "CC01")
        => new() { MachineId = machine, StopStart = start, StopEnd = start.AddMinutes(30), ShiftDate = start.Date, ShiftId = 1, Team = team, CauseCode = cause, Component = component };

    private static IXLWorksheet Sheet(XLWorkbook book, string name) => book.Worksheet(name);
    private static string[] Column(IXLWorksheet sheet, int column) => sheet.RowsUsed().Skip(1).Select(r => r.Cell(column).GetString()).ToArray();
    private static bool IsPdf(byte[] file) => System.Text.Encoding.ASCII.GetString(file, 0, 4) == "%PDF";

    [Fact]
    public async Task Statistics_export_what_the_account_sees()
    {
        using var app = new TestApp(); // 17/11 10:00
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var planning = new PlanningRepository(app.AppData, live.Factory);
        var day = app.Clock.Now.Date;
        await planning.SaveQualificationAsync(Stop(day.AddHours(8).AddMinutes(30), "Equipe B", "MECA", "Capteur"));
        await planning.SaveQualificationAsync(Stop(day.AddDays(-1).AddHours(8), "Equipe A", "ELEC", "Moteur"));
        var settings = new AppSettings();
        var service = new StopStatsService(live.Factory, app.Options, settings, new TeamScheduleService(settings), app.Clock);
        var filter = new StatsFilter(7, null, null, false);

        var all = await service.LoadAsync(admin, filter);
        // Before the run hours are read: exported all the same, the two figures
        // that need them said to be missing.
        Assert.True(all.Pending);
        var early = all.ForExport();
        Assert.False(early.Pending);
        Assert.True(all.Pending);
        Assert.Equal(2, early.Tiles.Count(t => t.Hint == "pas encore calculé au moment de l'export"));
        var (name, _, bytes) = MaintenanceExport.Statistics(admin, all, "", app.Clock.Now, pdf: false);
        Assert.StartsWith("statistiques_arrets_202611", name);
        using (var book = new XLWorkbook(new MemoryStream(bytes)))
        {
            Assert.Equal(new[] { "Capteur", "Moteur" }, Column(Sheet(book, "Pareto par composant"), 1).Order());
            Assert.Equal(0.5, Sheet(book, "Par cause").Cell(2, 2).GetDouble());
        }
        Assert.True(IsPdf(MaintenanceExport.Statistics(admin, all, "", app.Clock.Now, pdf: true).Bytes));

        // A chef: the own team's figures only, in the file as on the screen.
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        var mine = await service.LoadAsync(chef, filter with { Team = "Equipe A" });
        using (var book = new XLWorkbook(new MemoryStream(MaintenanceExport.Statistics(chef, mine, "", app.Clock.Now, pdf: false).Bytes)))
        {
            Assert.Equal(new[] { "Capteur" }, Column(Sheet(book, "Pareto par composant"), 1));
            Assert.Equal(new[] { "Equipe B" }, Column(Sheet(book, "Par équipe"), 1));
        }

        var screen = await app.UserAsync(admin, "ecran", "ecran-dashboard");
        Assert.False(MaintenanceExport.Allowed(screen, NativePage.StopStatistics));
        Assert.Throws<AccessDeniedException>(() => MaintenanceExport.Statistics(screen, all, "", app.Clock.Now, pdf: true));
    }

    [Theory]
    [InlineData(PlanRange.Day)]
    [InlineData(PlanRange.Week)]
    [InlineData(PlanRange.Month)]
    public async Task The_planning_exports_the_lines_on_the_board(PlanRange range)
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var admin = await app.SetupAdminAsync();
        var service = new PlanningBoardService(live.Factory, app.Options, new AppSettings(), app.Clock);
        var author = new ChangeAuthor("admin", "Admin", "PC-TEST");
        var machines = await service.MachinesAsync(admin);
        var day = app.Clock.Now.Date;
        await service.SaveEventAsync(admin, author, machines, new EventForm(SlotKind.Maintenance, "CC01", "Graissage", day, "14:00", day, "15:30"), null, null);
        await service.SaveEventAsync(admin, author, machines, new EventForm(SlotKind.PlannedStop, "PC01", "Jour férié", day, "06:00", day, "14:00"), null, null);

        async Task<PlanData> ReadAsync(params string[] shown) => await service.LoadAsync(admin, machines, shown, range, PlanningBoard.StartOf(app.Clock.Now, range));
        var data = await ReadAsync("CC01");
        using var book = new XLWorkbook(new MemoryStream(MaintenanceExport.Planning(admin, data, PlanningBoard.Build(data), app.Clock.Now, pdf: false).Bytes));
        var slots = Sheet(book, "Maintenances et arrêts");
        Assert.Equal(new[] { "Graissage" }, Column(slots, 3));
        Assert.Equal((day.AddHours(14), 1.5, "à venir"), (slots.Cell(2, 4).GetDateTime(), slots.Cell(2, 6).GetDouble(), slots.Cell(2, 7).GetString()));

        data = await ReadAsync("CC01", "PC01");
        Assert.True(IsPdf(MaintenanceExport.Planning(admin, data, PlanningBoard.Build(data), app.Clock.Now, pdf: true).Bytes));

        // A chef has no planning, and no line shown gives no empty file.
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        Assert.Throws<AccessDeniedException>(() => MaintenanceExport.Planning(chef, data, PlanningBoard.Build(data), app.Clock.Now, pdf: true));
        var none = await ReadAsync();
        Assert.Throws<RuleViolationException>(() => MaintenanceExport.Planning(admin, none, PlanningBoard.Build(none), app.Clock.Now, pdf: true));
    }
}
