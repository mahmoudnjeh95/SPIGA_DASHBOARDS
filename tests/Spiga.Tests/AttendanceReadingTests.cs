using Spiga.Core.Security;
using Spiga.Core.Staff;
using Xunit;

namespace Spiga.Tests;

// What the reports and the paper sheet read from the pointage. Test plant:
// Matin = Equipe B, Après-midi and Nuit = Equipe A.
public class AttendanceReadingTests
{
    private static readonly DateTime Today = new(2026, 11, 17);

    private sealed record Setup(Actor Resp, Actor ChefB, Employee Triki, Employee Clean, Employee Carton, Employee OtherA);

    private static async Task<Setup> TeamAsync(TestApp app)
    {
        app.Clock.Now = Today.AddHours(15);
        var admin = await app.SetupAdminAsync();
        var resp = await app.UserAsync(admin, "resp.prod", "resp-production");
        var chefB = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        Task<Employee> Add(string name, string team, StaffFunction f, string? machine = null)
            => app.Staff.AddEmployeeAsync(resp, new EmployeeDraft(name, ""), new PostingDraft(Today.AddDays(-30), team, f, machine, null));
        return new Setup(resp, chefB, await Add("TRIKI Faez", "Equipe B", StaffFunction.Conducteur, "PC01"),
            await Add("ZIED Net", "Equipe B", StaffFunction.Nettoyage), await Add("ALI Carton", "Equipe B", StaffFunction.MiseEnCarton),
            await Add("AYADI Khalil", "Equipe A", StaffFunction.Conducteur, "PL01"));
    }

    private static async Task<AttendanceSheet> PointAsync(TestApp app, Actor actor, DateTime date, int shift, bool validate)
    {
        var sheet = await app.Attendance.OpenAsync(actor, date, shift);
        foreach (var l in sheet.Lines)
            l.Status = LineStatus.Present;
        return await app.Attendance.SaveAsync(actor, sheet, validate, null);
    }

    [Fact]
    public async Task The_sheets_missing_or_not_validated_are_counted()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        Assert.Equal(0, (await app.Attendance.GapsAsync(t.Resp, Perm.PointageVoir, Today.AddDays(-10), Today)).Expected);
        await PointAsync(app, t.Resp, Today.AddDays(-3), 1, validate: true);
        await PointAsync(app, t.Resp, Today.AddDays(-2), 1, validate: false);

        // Three days of three postes since the first sheet, and this morning's.
        var gaps = await app.Attendance.GapsAsync(t.Resp, Perm.PointageVoir, Today.AddDays(-10), Today);
        Assert.Equal((10, 1, 1, 8), (gaps.Expected, gaps.Validated, gaps.Drafts, gaps.Missing));
        Assert.False(gaps.Complete);
        Assert.Equal("1 feuille non validée, 8 feuilles manquantes", gaps.Describe());
        Assert.Equal((4, 1, 1, 2), (gaps.For("Equipe B").Expected, gaps.For("Equipe B").Validated, gaps.For("Equipe B").Drafts, gaps.For("Equipe B").Missing));
        // A chef counts his team only.
        Assert.Equal(4, (await app.Attendance.GapsAsync(t.ChefB, Perm.PointageVoir, Today.AddDays(-10), Today)).Expected);
    }

    [Fact]
    public async Task A_chef_is_told_of_the_older_sheets_he_can_no_longer_open()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        await PointAsync(app, t.Resp, Today.AddDays(-4), 1, validate: true);
        await PointAsync(app, t.Resp, Today.AddDays(-3), 1, validate: false);
        await PointAsync(app, t.Resp, Today.AddDays(-2), 1, validate: true);
        Assert.DoesNotContain(await app.Attendance.MissingAsync(t.ChefB, app.Attendance.ReminderFrom(t.ChefB)), m => m.Date < Today.AddDays(-1));
        Assert.Equal((Today.AddDays(-3), 1, "Equipe B", SheetStatus.Brouillon), Assert.Single(await app.Attendance.OutOfReachAsync(t.ChefB)));
        // The responsable opens them himself: they are in his own reminder.
        Assert.Empty(await app.Attendance.OutOfReachAsync(t.Resp));
        Assert.Contains(await app.Attendance.MissingAsync(t.Resp, app.Attendance.ReminderFrom(t.Resp)), m => m.Date == Today.AddDays(-3) && m.ShiftId == 1);
    }

    [Fact]
    public async Task The_paper_sheet_of_a_day_the_chef_may_not_see_is_not_blank()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        await PointAsync(app, t.Resp, Today.AddDays(-3), 1, validate: true);
        Assert.True(app.Attendance.PaperHidden(t.ChefB, Today.AddDays(-3)));
        Assert.Empty(await app.Attendance.PaperAsync(t.ChefB, Today.AddDays(-3)));
        Assert.True((await app.Attendance.PaperAsync(t.Resp, Today.AddDays(-3))).Single(p => p.ShiftId == 1).Filled);
        // A blank form in advance still prints.
        Assert.False(app.Attendance.PaperHidden(t.ChefB, Today.AddDays(5)));
        Assert.Equal(3, Assert.Single(await app.Attendance.PaperAsync(t.ChefB, Today.AddDays(5))).Sheet.Lines.Count);
    }

    [Fact]
    public async Task The_paper_sheet_shows_a_permutation_made_before_the_sheet_is_saved()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var sheet = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        await app.Attendance.PermuteAsync(t.ChefB, sheet, t.Triki.Id, t.OtherA.Id);
        var paper = Assert.Single(await app.Attendance.PaperAsync(t.ChefB, Today));
        Assert.False(paper.Filled);
        var gone = paper.Sheet.Lines.Single(l => l.EmployeeId == t.Triki.Id);
        Assert.Equal((LineStatus.Ailleurs, "AYADI Khalil"), (gone.Status, gone.PermutedWith));
        var came = paper.Sheet.Lines.Single(l => l.EmployeeId == t.OtherA.Id);
        Assert.True(came.IsRenfort);
        Assert.Null(came.EntryAt);
    }

    [Fact]
    public async Task Cleaning_and_carton_workers_are_not_mixed()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var lines = (await app.Attendance.OpenAsync(t.ChefB, Today, 1)).Lines;
        Assert.Equal(new[] { t.Triki.Id, t.Clean.Id, t.Carton.Id }, lines.Select(l => l.EmployeeId));
    }

    [Fact]
    public async Task A_corrected_name_shows_on_the_sheets_already_validated()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        await PointAsync(app, t.Resp, Today, 1, validate: true);
        await app.Staff.UpdateEmployeeAsync(t.Resp, t.Triki.Id, new EmployeeDraft("TRIKI Fayez", ""), true);
        foreach (var lines in new[]
                 {
                     (await app.Attendance.ValidatedAsync(t.Resp, Perm.PointageVoir, Today, Today)).Single().Lines,
                     (await app.Attendance.SheetsAsync(t.Resp, Perm.PointageVoir, Today, Today)).Single().Lines,
                     (await app.Attendance.OpenAsync(t.Resp, Today, 1)).Lines,
                     (await app.Attendance.PaperAsync(t.ChefB, Today)).Single().Sheet.Lines,
                 })
            Assert.Equal("TRIKI Fayez", lines.Single(l => l.EmployeeId == t.Triki.Id).FullName);
        // The sheet itself keeps what was written.
        Assert.Contains((await app.AttendanceStore.ListAsync(Today, Today)).Single().Lines, l => l.FullName == "TRIKI Faez");
    }
}
