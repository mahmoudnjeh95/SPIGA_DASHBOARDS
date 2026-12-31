using System.Reflection;
using ClosedXML.Excel;
using Spiga.Core.Security;
using SpigaDashboards.App.Services;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.ViewModels;

namespace Spiga.Tests;

// The signed-in session of a window or browser tab (UserSession, with a
// fake browser storage), the screens each account may open, and the
// exported files.
public class SessionAndExportTests
{
    // The browser's sessionStorage / localStorage, in memory.
    private sealed class MemoryStore : ISessionStore
    {
        public (int UserId, DateTime LastActivity)? Session;
        public (int UserId, string Stamp)? Device;
        public SpigaMode? Mode;
        public int Clears;

        public Task SaveAsync(int userId, DateTime lastActivity) { Session = (userId, lastActivity); return Task.CompletedTask; }
        public Task<(int UserId, DateTime LastActivity)?> LoadAsync() => Task.FromResult(Session);
        public Task ClearAsync() { Session = null; Mode = null; Clears++; return Task.CompletedTask; }
        public Task SaveModeAsync(SpigaMode? mode) { Mode = mode; return Task.CompletedTask; }
        public Task<SpigaMode?> LoadModeAsync() => Task.FromResult(Mode);
        public bool CanRememberDevice => true;
        public Task RememberDeviceAsync(int userId, string stamp) { Device = (userId, stamp); return Task.CompletedTask; }
        public Task<(int UserId, string Stamp)?> LoadDeviceAsync() => Task.FromResult(Device);
        public Task ForgetDeviceAsync() { Device = null; return Task.CompletedTask; }
    }

    private static void RunIdleCheck(UserSession session)
        => typeof(UserSession).GetMethod("CheckIdle", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(session, null);

    [Fact]
    public async Task The_session_locks_after_the_idle_time_and_activity_postpones_it()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var store = new MemoryStore();
        using var session = new UserSession(app.Auth, app.Clock, store);
        await session.SignInAsync(admin);
        Assert.Equal(admin.User.Id, store.Session!.Value.UserId);

        app.Clock.Now = app.Clock.Now.AddMinutes(14);
        RunIdleCheck(session);
        Assert.False(session.IsLocked);
        session.Touch();
        app.Clock.Now = app.Clock.Now.AddMinutes(14);
        RunIdleCheck(session);
        Assert.False(session.IsLocked);
        app.Clock.Now = app.Clock.Now.AddMinutes(1);
        RunIdleCheck(session);
        Assert.True(session.IsLocked);
        // The lock keeps the account (to unlock with its password).
        Assert.NotNull(session.Actor);
        await Task.Delay(100);
        Assert.Contains(await app.AuditAsync(), e => e.Action == Spiga.Core.Audit.AuditActions.SessionLocked);
    }

    [Fact]
    public async Task Without_inactivity_lock_the_session_never_locks()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { SessionTimeoutMinutes = 0 });
        using var session = new UserSession(app.Auth, app.Clock, new MemoryStore());
        await session.SignInAsync(admin);
        app.Clock.Now = app.Clock.Now.AddDays(3);
        RunIdleCheck(session);
        Assert.False(session.IsLocked);
    }

    [Fact]
    public async Task Unlocking_needs_the_password_and_too_many_failures_sign_out()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var store = new MemoryStore();
        using var session = new UserSession(app.Auth, app.Clock, store);
        await session.SignInAsync(chef);
        app.Clock.Now = app.Clock.Now.AddMinutes(20);
        RunIdleCheck(session);
        Assert.True(session.IsLocked);

        Assert.Equal(LoginStatus.InvalidCredentials, (await session.UnlockAsync("wrong-password1")).Status);
        Assert.True(session.IsLocked);
        Assert.Equal(LoginStatus.Success, (await session.UnlockAsync("Password2026x")).Status);
        Assert.False(session.IsLocked);

        app.Clock.Now = app.Clock.Now.AddMinutes(20);
        RunIdleCheck(session);
        for (var i = 0; i < 4; i++)
            await session.UnlockAsync("wrong-password1");
        Assert.Equal(LoginStatus.Locked, (await session.UnlockAsync("wrong-password1")).Status);
        Assert.Null(session.Actor);
        Assert.Null(store.Session);
    }

    [Fact]
    public async Task A_disabled_account_is_signed_out_at_its_next_navigation()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var store = new MemoryStore();
        using var session = new UserSession(app.Auth, app.Clock, store);
        await session.SignInAsync(chef);
        await app.Admin.UpdateUserAsync(admin, chef.User.Id, new UserDraft("chef.b", "chef.b", chef.User.Assignments, IsActive: false));
        await session.RefreshAsync();
        Assert.Null(session.Actor);
        Assert.Null(store.Session);
    }

    [Fact]
    public async Task A_right_removed_by_an_administrator_applies_at_the_next_navigation()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        using var session = new UserSession(app.Auth, app.Clock, new MemoryStore());
        await session.SignInAsync(chef);
        Assert.True(session.Can(Perm.DechetsValider));
        var notified = 0;
        session.Changed += () => notified++;

        var role = await app.RoleAsync("chef-equipe");
        await app.Admin.UpdateRoleAsync(admin, role.Id, new RoleChange(role.Name, "", true, role.Permissions.With(Perm.DechetsValider, false), role.AssignableRoleIds));
        await session.RefreshAsync();
        Assert.False(session.Can(Perm.DechetsValider));
        Assert.Equal(1, notified);
    }

    [Fact]
    public async Task Signing_out_clears_the_tab_writes_the_journal_and_forgets_a_remembered_tv()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var tv = await app.UserAsync(admin, "ecran", "ecran-tv");
        var store = new MemoryStore();
        using var session = new UserSession(app.Auth, app.Clock, store);
        await session.SignInAsync(tv);
        await session.RememberDeviceAsync();
        Assert.NotNull(store.Device);
        Assert.True(session.OnTvDevice);

        await session.SignOutAsync();
        Assert.Null(session.Actor);
        Assert.Null(store.Session);
        Assert.Null(store.Device);
        Assert.Contains(await app.AuditAsync(), e => e.Action == Spiga.Core.Audit.AuditActions.Logout && e.UserLogin == "ecran");
    }

    [Fact]
    public async Task A_remembered_device_of_an_account_without_tv_right_is_forgotten()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var store = new MemoryStore { Device = (chef.User.Id, AuthService.DeviceStamp((await app.Users.GetAsync(chef.User.Id))!)) };
        using var session = new UserSession(app.Auth, app.Clock, store);
        Assert.False(await session.TryResumeDeviceAsync());
        Assert.Null(store.Device);
        Assert.Null(session.Actor);
    }

    [Fact]
    public async Task A_hall_screen_is_never_locked_nor_journaled()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var store = new MemoryStore();
        using var session = new UserSession(app.Auth, app.Clock, store);
        session.EnterScreen(admin);
        app.Clock.Now = app.Clock.Now.AddDays(1);
        RunIdleCheck(session);
        Assert.False(session.IsLocked);
        await session.ToggleThemeAsync();
        Assert.Equal("light", (await app.Users.GetAsync(admin.User.Id))!.Theme);
        await session.SignOutAsync();
        Assert.Null(store.Session);
        Assert.DoesNotContain(await app.AuditAsync(), e => e.Action == Spiga.Core.Audit.AuditActions.Logout);
    }

    [Fact]
    public async Task A_resumed_tab_of_a_temporary_password_is_refused_and_cleared()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        await app.Admin.ResetPasswordAsync(admin, chef.User.Id);
        var store = new MemoryStore { Session = (chef.User.Id, app.Clock.Now) };
        using var session = new UserSession(app.Auth, app.Clock, store);
        Assert.False(await session.TryResumeAsync());
        Assert.Null(store.Session);
    }

    // ---------- what each account opens ----------

    [Theory]
    [InlineData("operateur", new[] { SpigaMode.App })]
    [InlineData("ecran-tv", new[] { SpigaMode.Tv })]
    [InlineData("ecran-dashboard", new[] { SpigaMode.Dashboard })]
    public async Task Each_template_opens_its_screens(string role, SpigaMode[] expected)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var actor = await app.UserAsync(admin, "compte.test", role);
        Assert.Equal(expected, OpenModes.For(actor));
        Assert.Empty(OpenModes.For(null));
        Assert.Equal(new[] { SpigaMode.App, SpigaMode.Dashboard, SpigaMode.Tv }, OpenModes.For(admin));
    }

    [Fact]
    public async Task Station_settings_need_the_right_over_the_whole_plant()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        Assert.True(NativePages.IsAllowed(admin, NativePage.Settings));
        Assert.False(NativePages.IsAllowed(null, NativePage.Settings));
        var op = await app.UserAsync(admin, "op.b", "operateur");
        foreach (var page in Enum.GetValues<NativePage>())
            Assert.False(NativePages.IsAllowed(op, page) && page is NativePage.Settings or NativePage.StopPlanning or NativePage.StopQualification, page.ToString());
        Assert.False(NativeAccess.None.Machines!.Allows("PC01", "Pate courte"));
    }

    [Theory]
    [InlineData("production/tableau-de-bord", NativePage.Dashboard)]
    [InlineData("admin/parametres", NativePage.Settings)]
    [InlineData("maintenance/arrets", NativePage.Stops)]
    public void Native_routes_round_trip(string route, NativePage page)
    {
        Assert.Equal(route, NativePages.Route(page));
        Assert.Equal(page, NativePages.FromRoute(route));
        Assert.Null(NativePages.FromRoute("admin/parametres/../acces"));
        Assert.Equal("maintenance/planification?ligne=PC%2001&composant=Vis%20%26%20joint",
            NativePages.PreventiveRoute("PC 01", "Vis & joint"));
    }

    // ---------- exports ----------

    private static ProductionReport HostileReport()
        => new()
        {
            From = new DateTime(2026, 11, 1),
            To = new DateTime(2026, 11, 18),
            FilterLabel = "=HYPERLINK(\"http://evil.example\",\"clic\")",
            GeneratedAt = new DateTime(2026, 11, 17, 12, 0, 0),
            Summary = new KpiSummary { TotalBags = 1000, TrsPercent = 75 },
            TrsTarget = 80,
            Machines = new[]
            {
                new MachineReportRow("PC01", "=cmd|' /C calc'!A0", "Pate courte", 80, new KpiSummary { TotalBags = 600, TrsPercent = 70 }),
                new MachineReportRow("PC02", "@SUM(1+1)*cmd|' /C calc'!A0", "Pate courte", 80, new KpiSummary { TotalBags = 400, TrsPercent = 82 }),
                new MachineReportRow("PC03", "+1+1", "Pate courte", 80, new KpiSummary()),
            },
            Teams = new[] { new GroupReportRow("=1+2", new KpiSummary { TotalBags = 1000 }) },
            ChartSteps = new[]
            {
                new DashboardCharts.Step("=SUM(A1:A9)", new[]
                {
                    new ProductionBucket
                    {
                        MachineId = "PC01", ProductionId = "P1", ShiftId = 1, StartTime = new DateTime(2026, 11, 17, 8, 0, 0),
                        EndTime = new DateTime(2026, 11, 17, 9, 0, 0), TotalBags = 600, BagsInTolerance = 590, ObservedMinutes = 60,
                        RunMinutes = 55, SteadyBags = 600, SteadyMinutes = 55, NominalRate = 12, IdealMinutes = 50, RatedRunMinutes = 55,
                    },
                }),
            },
        };

    [Fact]
    public void Excel_export_opens_and_never_turns_names_into_formulas()
    {
        var bytes = ExportService.ExcelBytes(HostileReport());
        Assert.True(bytes.Length > 1000);
        Assert.Equal((byte)'P', bytes[0]); // zip container
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        Assert.NotEmpty(workbook.Worksheets);
        var cells = workbook.Worksheets.SelectMany(s => s.CellsUsed()).ToList();
        Assert.DoesNotContain(cells, c => c.HasFormula);
        Assert.Contains(cells, c => c.GetString().Contains("=cmd|"));
        Assert.Contains(cells, c => c.GetString().Contains("SPIGA - Rapport de production"));
    }

    [Fact]
    public void Pdf_export_is_a_pdf()
    {
        var bytes = ExportService.PdfBytes(HostileReport());
        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
    }

    [Fact]
    public void The_period_text_ends_the_day_before_the_exclusive_end()
    {
        Assert.Equal("du 01/11/2026 au 01/11/2026", new ProductionReport { From = new DateTime(2026, 11, 1), To = new DateTime(2026, 11, 2) }.PeriodText);
    }

    // The PDF is a summary: a year of hours stays in the workbook.
    [Fact]
    public void The_hourly_detail_is_in_the_workbook_only()
    {
        var hours = Enumerable.Range(0, 3000).Select(i => new HistoryRow
        {
            StartTime = new DateTime(2026, 1, 1).AddHours(i), MachineName = "PC01", ProductName = "Penne", TotalBags = 1000 + i, ProductionKg = 500.5,
        }).ToList();
        var report = new ProductionReport
        {
            From = new DateTime(2026, 1, 1), To = new DateTime(2026, 5, 6), Detail = hours,
            Stops = Enumerable.Range(1, 12).Select(i => new StopCauseRow("Cause " + i, 600 - i, i)).ToList(),
        };
        using var pdf = PdfSharpCore.Pdf.IO.PdfReader.Open(new MemoryStream(ExportService.PdfBytes(report)), PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.InformationOnly);
        Assert.InRange(pdf.PageCount, 2, 5);
        using var workbook = new XLWorkbook(new MemoryStream(ExportService.ExcelBytes(report)));
        var detail = workbook.Worksheet("Détail horaire");
        Assert.Equal(3001, detail.LastRowUsed()!.RowNumber());
        Assert.Equal((3999.0, "#,##0"), (detail.Cell(3001, 11).GetDouble(), detail.Cell(3001, 11).Style.NumberFormat.Format));
        Assert.Equal("dd/MM/yyyy HH:mm", detail.Cell(3001, 1).Style.DateFormat.Format);
        Assert.Equal(13, workbook.Worksheet("Arrêts par cause").LastRowUsed()!.RowNumber());
        Assert.All(workbook.Worksheets, s => Assert.Equal((XLPaperSize.A4Paper, XLPageOrientation.Landscape), (s.PageSetup.PaperSize, s.PageSetup.PageOrientation)));
    }

    // An account without the stops: no sheet and no empty chart about them.
    [Fact]
    public void A_report_without_the_stops_does_not_mention_them()
    {
        using var workbook = new XLWorkbook(new MemoryStream(ExportService.ExcelBytes(HostileReport())));
        Assert.DoesNotContain(workbook.Worksheets, s => s.Name.Contains("Arrêts"));
        Assert.DoesNotContain(workbook.Worksheets.First().CellsUsed(), c => c.GetString().Contains("arrêt"));
    }

    // A report with no time step (no production at all in the range): the
    // export should give an empty workbook, not fail.
    [Fact]
    public void An_empty_period_still_exports()
    {
        var empty = new ProductionReport { From = new DateTime(2026, 11, 1), To = new DateTime(2026, 11, 2) };
        Assert.NotEmpty(ExportService.ExcelBytes(empty));
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(ExportService.PdfBytes(empty), 0, 4));
        Assert.Equal("du 01/11/2026 au 01/11/2026", empty.PeriodText);
    }
}
