using Spiga.Core.Audit;
using Spiga.Core.Security;
using Spiga.Core.Staff;

namespace Spiga.Tests;

// The pointage draft that saves itself. Test plant: Matin = Equipe B,
// Après-midi = Equipe A; now = 17/11/2026 13:30 (the morning can be validated).
public class PointageAutoSaveTests
{
    private static readonly DateTime Today = new(2026, 11, 17);

    private sealed record Setup(TestApp App, Actor Resp, Actor ChefB, Actor ChefA, Dictionary<string, int> Id);

    private static async Task<Setup> TeamAsync(TestApp app)
    {
        app.Clock.Now = Today.AddHours(13).AddMinutes(30);
        var admin = await app.SetupAdminAsync();
        var resp = await app.UserAsync(admin, "resp.prod", "resp-production");
        var chefB = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        var chefA = await app.UserAsync(admin, "chef.a", "chef-equipe", TestApp.Team("Equipe A"));
        var id = new Dictionary<string, int>();
        foreach (var (name, team) in new[] { ("ALPHA", "Equipe B"), ("BETA", "Equipe B"), ("GAMMA", "Equipe A") })
            id[name] = (await app.Staff.AddEmployeeAsync(resp, new EmployeeDraft(name, ""), new PostingDraft(Today.AddDays(-30), team, StaffFunction.Nettoyage, null, null))).Id;
        return new Setup(app, resp, chefB, chefA, id);
    }

    private static AttendanceLine Line(AttendanceSheet s, int id) => s.Lines.Single(l => l.EmployeeId == id);

    [Fact]
    public async Task It_saves_a_draft_and_never_validates()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var sheet = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        // Everyone confirmed, at an hour when it can be validated.
        foreach (var l in sheet.Lines)
            l.Status = LineStatus.Present;

        var first = await app.Attendance.AutoSaveAsync(t.ChefB, sheet);
        Assert.Equal(SheetStatus.Brouillon, first.Saved!.Status);
        Assert.True(sheet.IsNew);
        sheet.Adopt(first.Saved, sheet.Clone());
        Assert.Equal((first.Saved.Id, 1), (sheet.Id, sheet.Version));

        // Nothing changed since: no version more, no line more.
        Assert.Equal(1, (await app.Attendance.AutoSaveAsync(t.ChefB, sheet)).Saved!.Version);
        var revision = Assert.Single(await app.Attendance.HistoryAsync(t.ChefB, sheet));
        Assert.Equal(AuditActions.SheetAutoSaved, revision.Action);
        Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.SheetAutoSaved);

        // « Valider » goes on from it.
        Assert.Equal(SheetStatus.Validee, (await app.Attendance.SaveAsync(t.ChefB, sheet, validate: true, null)).Status);
    }

    // The sheet is written, the audit journal is not: saved all the same, and
    // the next save is not told that the chef changed the sheet themself.
    [Fact]
    public async Task A_journal_that_fails_does_not_stop_it()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var sheet = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        using (var c = await app.Db.OpenAsync())
            await Dapper.SqlMapper.ExecuteAsync(c, "ALTER TABLE AuditLog RENAME TO AuditAway");
        var first = await app.Attendance.AutoSaveAsync(t.ChefB, sheet);
        Assert.NotNull(first.Trouble);
        sheet.Adopt(first.Saved!, sheet.Clone());
        using (var c = await app.Db.OpenAsync())
            await Dapper.SqlMapper.ExecuteAsync(c, "ALTER TABLE AuditAway RENAME TO AuditLog");

        Line(sheet, t.Id["BETA"]).Status = LineStatus.Present;
        var next = await app.Attendance.AutoSaveAsync(t.ChefB, sheet);
        Assert.Equal((2, false, null), (next.Saved!.Version, next.Stop, next.Trouble));
    }

    [Theory]
    [InlineData(false, "resp.prod a modifié cette feuille à 13:30.")]
    [InlineData(true, "resp.prod a validé cette feuille à 13:30.")]
    public async Task It_never_writes_over_someone_else(bool validated, string why)
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var mine = (await app.Attendance.AutoSaveAsync(t.ChefB, await app.Attendance.OpenAsync(t.ChefB, Today, 1))).Saved!;

        var theirs = await app.Attendance.OpenAsync(t.Resp, Today, 1);
        foreach (var l in theirs.Lines)
            l.Status = LineStatus.Present;
        Line(theirs, t.Id["ALPHA"]).ExitAt = Today.AddHours(13);
        theirs = await app.Attendance.SaveAsync(t.Resp, theirs, validated, null);

        Line(mine, t.Id["BETA"]).Status = LineStatus.Present;
        var result = await app.Attendance.AutoSaveAsync(t.ChefB, mine);
        Assert.Null(result.Saved);
        Assert.True(result.Stop);
        Assert.Equal(why, result.Problem);
        var stored = await app.Attendance.OpenAsync(t.Resp, Today, 1);
        Assert.Equal((theirs.Version, theirs.Status), (stored.Version, stored.Status));
        Assert.Equal(Today.AddHours(13), Line(stored, t.Id["ALPHA"]).ExitAt);
    }

    [Fact]
    public async Task Two_people_start_the_same_sheet_the_second_is_told()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var mine = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        await app.Attendance.SaveAsync(t.Resp, await app.Attendance.OpenAsync(t.Resp, Today, 1), validate: false, null);
        var result = await app.Attendance.AutoSaveAsync(t.ChefB, mine);
        Assert.True(result.Stop);
        Assert.StartsWith("resp.prod a modifié", result.Problem);
    }

    [Fact]
    public async Task A_validated_sheet_is_never_touched_even_at_the_same_version()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var sheet = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        foreach (var l in sheet.Lines)
            l.Status = LineStatus.Present;
        sheet = await app.Attendance.SaveAsync(t.ChefB, sheet, validate: true, null);
        Line(sheet, t.Id["ALPHA"]).ExitAt = Today.AddHours(12);
        Assert.True((await app.Attendance.AutoSaveAsync(t.ChefB, sheet)).Stop);
        Assert.Equal(sheet.Version, (await app.Attendance.OpenAsync(t.ChefB, Today, 1)).Version);
    }

    // Present here moves the person out of the sheet where he was absent:
    // that sheet is another chef's, only « Enregistrer » may change it.
    [Fact]
    public async Task It_does_not_change_the_sheet_of_another_team()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var morning = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        foreach (var l in morning.Lines)
            l.Status = LineStatus.Present;
        var beta = Line(morning, t.Id["BETA"]);
        (beta.Status, beta.Absence, beta.EntryAt, beta.ExitAt) = (LineStatus.Absent, AbsenceCode.A, null, null);
        morning = await app.Attendance.SaveAsync(t.ChefB, morning, validate: true, null);

        app.Clock.Now = Today.AddHours(16);
        var afternoon = await app.Attendance.OpenAsync(t.ChefA, Today, 2);
        var renfort = await app.Attendance.RenfortLineAsync(afternoon, t.Id["BETA"]);
        renfort.Status = LineStatus.Present;
        afternoon.Lines.Add(renfort);
        var result = await app.Attendance.AutoSaveAsync(t.ChefA, afternoon);
        Assert.Null(result.Saved);
        Assert.False(result.Stop);
        Assert.Contains("Equipe B", result.Problem);
        Assert.Equal(morning.Version, (await app.Attendance.OpenAsync(t.ChefB, Today, 1)).Version);
        Assert.True((await app.Attendance.OpenAsync(t.ChefA, Today, 2)).IsNew);

        // Asked by the chef: as before.
        await app.Attendance.SaveAsync(t.ChefA, afternoon, validate: false, null);
        Assert.Equal(LineStatus.Ailleurs, Line(await app.Attendance.OpenAsync(t.ChefB, Today, 1), t.Id["BETA"]).Status);
    }

    [Fact]
    public async Task What_the_rules_refuse_is_said_and_not_saved()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        await app.Overtime.BanAsync(t.Resp, t.Id["ALPHA"], "santé");
        var sheet = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        Line(sheet, t.Id["ALPHA"]).Status = LineStatus.Present;
        Line(sheet, t.Id["ALPHA"]).ExitAt = Today.AddHours(16);
        var result = await app.Attendance.AutoSaveAsync(t.ChefB, sheet);
        Assert.Null(result.Saved);
        Assert.False(result.Stop);
        Assert.Contains("ALPHA", result.Problem);
        Assert.True((await app.Attendance.OpenAsync(t.ChefB, Today, 1)).IsNew);
    }

    [Fact]
    public async Task What_is_typed_during_the_save_stays_and_goes_with_the_next_one()
    {
        using var app = new TestApp();
        var t = await TeamAsync(app);
        var sheet = await app.Attendance.OpenAsync(t.ChefB, Today, 1);
        var (alpha, beta) = (Line(sheet, t.Id["ALPHA"]), Line(sheet, t.Id["BETA"]));
        alpha.Status = LineStatus.Present;
        var sent = sheet.Clone();
        var saved = (await app.Attendance.AutoSaveAsync(t.ChefB, sent)).Saved!;
        alpha.ExitAt = Today.AddHours(12);
        beta.Status = LineStatus.Present;

        sheet.Adopt(saved, sent);
        // The same rows: the screen holds them.
        Assert.Same(alpha, Line(sheet, t.Id["ALPHA"]));
        Assert.Equal((Today.AddHours(12), LineStatus.Present), (alpha.ExitAt, beta.Status));

        var next = (await app.Attendance.AutoSaveAsync(t.ChefB, sheet)).Saved!;
        Assert.Equal(2, next.Version);
        Assert.Equal(Today.AddHours(12), Line(next, t.Id["ALPHA"]).ExitAt);
        Assert.Equal(LineStatus.Present, Line(next, t.Id["BETA"]).Status);
    }

    [Fact]
    public void One_save_a_minute_at_most_and_a_minute_late_at_most()
    {
        var now = Today.AddHours(10);
        double Wait(int firstChange, int? lastTry) => DraftPace.Wait(now, now.AddSeconds(-firstChange), lastTry is { } s ? now.AddSeconds(-s) : null).TotalSeconds;
        Assert.Equal(10, Wait(0, null));
        // Typing without a pause for 55 s, then for more than a minute.
        Assert.Equal(5, Wait(55, null));
        // Late already: soon, never at once (planned again without end).
        Assert.Equal(1, Wait(60, null));
        Assert.Equal(1, Wait(600, 90));
        // Just saved: the next one waits for its minute.
        Assert.Equal(40, Wait(0, 20));
        Assert.Equal(10, Wait(0, 300));
    }
}
