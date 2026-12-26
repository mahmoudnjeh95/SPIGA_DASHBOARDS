using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using Xunit;

namespace Spiga.Tests;

// SH-02: a new rotation starts on a date; the days before keep theirs.
public sealed class RotationDateTests
{
    private static readonly DateTime From = new(2026, 12, 10);

    private static List<TeamRosterEntry> Always(int matin, int soir, int nuit) => new()
    {
        new() { CycleDay = 0, ShiftId = 1, TeamIndex = matin }, new() { CycleDay = 0, ShiftId = 2, TeamIndex = soir },
        new() { CycleDay = 0, ShiftId = 3, TeamIndex = nuit },
    };

    private static AppSettings Changed()
    {
        var s = new AppSettings { TeamRotation = new() { TeamNames = new[] { "A", "B", "C", "D" }, Pattern = Always(0, 1, 2) } };
        s.TeamRotation.Earlier = s.TeamRotation.EarlierBefore(From);
        s.TeamRotation.Pattern = Always(3, 0, 1);
        return s;
    }

    // The Nuit poste started at 22:00 the day before belongs to the old
    // rotation until 06:00.
    [Theory]
    [InlineData("2026-12-09 21:59", "B")]
    [InlineData("2026-12-09 22:00", "C")]
    [InlineData("2026-12-10 00:00", "C")]
    [InlineData("2026-12-10 05:59", "C")]
    [InlineData("2026-12-10 06:00", "D")]
    [InlineData("2026-12-10 22:00", "B")]
    [InlineData("2026-12-11 05:59", "B")]
    public void The_change_happens_at_06_00(string at, string team)
        => Assert.Equal(team, new TeamScheduleService(Changed()).GetCurrentTeam(DateTime.Parse(at, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Several_rotations_follow_each_other_and_one_before_replaces_the_later_ones()
    {
        var r = Changed().TeamRotation;
        r.Earlier = r.EarlierBefore(From.AddDays(10));
        r.Pattern = Always(2, 2, 2);
        Assert.Equal("ADC", string.Concat(new[] { -1, 0, 10 }.Select(d => r.TeamOn(From.AddDays(d), 1))));
        Assert.Equal(new[] { From, From.AddDays(10) }, r.Earlier.Select(e => e.Until));

        r.Earlier = r.EarlierBefore(From.AddDays(-5));
        r.Pattern = Always(1, 1, 1);
        Assert.Equal(From.AddDays(-5), Assert.Single(r.Earlier).Until);
        Assert.Equal("AB", r.TeamOn(From.AddDays(-6), 1) + r.TeamOn(From.AddDays(-5), 1));

        // On the very day of the last change: that one is replaced.
        r.Earlier = r.EarlierBefore(From.AddDays(-5));
        Assert.Single(r.Earlier);
    }

    [Fact]
    public void Settings_of_an_older_version_load_and_do_not_forget_the_past()
    {
        var known = Changed();
        // Without "Earlier": as a PC not updated yet writes them.
        var old = SharedSettings.Serialize(known);
        var start = old.IndexOf(",\"Earlier\":", StringComparison.Ordinal);
        old = old[..start] + old[(old.IndexOf(",\"DataStartDate\"", StringComparison.Ordinal) - 1)..];
        var read = SharedSettings.Deserialize(old)!;
        Assert.Null(read.TeamRotation.Earlier);
        read.ApplyTo(known);
        Assert.Equal("A", known.TeamRotation.TeamOn(From.AddDays(-1), 1));

        var fresh = new AppSettings();
        SharedSettings.Deserialize(old)!.ApplyTo(fresh);
        Assert.Equal("D", fresh.TeamRotation.TeamOn(From.AddDays(-1), 1));
    }

    [Fact]
    public async Task The_page_keeps_the_past_and_the_desktop_window_too()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new SharedSettingsTests.Site(app, live);
        var author = new ChangeAuthor("amel", "Amel", "PC");
        var editor = await site.OpenAsync();
        var day = editor.RotationFrom.Date;
        string Teams(DateTime d) => string.Join("/", Enumerable.Range(1, 3).Select(s => site.Settings.TeamRotation.TeamOn(d, s)));
        var (before, after) = (Teams(day.AddDays(-1)), Teams(day.AddDays(1)));

        Assert.False(editor.RotationChanged);
        editor.RotationStart = editor.RotationStart.AddDays(2);
        Assert.True(editor.RotationChanged);
        Assert.True((await editor.SaveAsync(author)).Ok);
        Assert.Equal(before, Teams(day.AddDays(-1)));
        Assert.NotEqual(after, Teams(day.AddDays(1)));
        var audit = Assert.Single(await app.AuditAsync(), e => e.Target == "Rotation des équipes");
        Assert.Contains($"à partir du {day:dd/MM/yyyy}", audit.NewValue);

        // The desktop knows no date: from today, and says so.
        var today = day.AddDays(-1);
        var snapshot = SharedSettings.Serialize(site.Settings);
        var past = Teams(today.AddDays(-1));
        site.Settings.TeamRotation.Pattern = Always(0, 1, 2);
        var saved = await site.Sync.PushAsync(snapshot);
        Assert.Contains($"à partir du {today:dd/MM/yyyy}", saved.Message);
        Assert.Equal(past, Teams(today.AddDays(-1)));
        Assert.Equal("Equipe D/Equipe B/Equipe C", Teams(today));
    }

    // ---- R6: the rotation saved last, corrected or taken back ----

    private static readonly ChangeAuthor Amel = new("amel", "Amel", "PC");

    private static string Nights(TeamRotationSettings r, DateTime from, int days)
        => string.Join(" ", Enumerable.Range(0, days).Select(i => r.TeamOn(from.AddDays(i), 3)));

    [Fact]
    public async Task A_wrong_date_is_corrected_and_the_earlier_rotations_stay()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new SharedSettingsTests.Site(app, live);
        var today = (await site.OpenAsync()).RotationFrom.AddDays(-1).Date;
        // A until J-60, B until J-30, C since: C saved with the wrong day.
        var opened = await site.Sync.OpenAsync();
        var wanted = opened.Settings.Clone();
        wanted.TeamRotation = new()
        {
            TeamNames = new[] { "A", "B", "C", "D" }, RotationStartDate = From, Pattern = Always(2, 3, 0),
            Earlier = new()
            {
                new() { Until = today.AddDays(-60), RotationStartDate = From, Pattern = Always(0, 1, 2) },
                new() { Until = today.AddDays(-30), RotationStartDate = From, Pattern = Always(1, 2, 3) },
            },
        };
        await site.Sync.SaveAsync(opened, wanted, Amel, Array.Empty<TeamRename>());
        var editor = await site.OpenAsync();
        Assert.Equal(today.AddDays(-30), editor.SavedFrom);
        Assert.False(editor.HasChanges);
        Assert.False(editor.CanCancelRotation);

        // On or before the one before: it would be lost.
        editor.SavedFrom = today.AddDays(-60);
        Assert.Equal(SettingsTab.Equipes, editor.Validate());
        editor.SavedFrom = today.AddDays(-28);
        Assert.Null(editor.Validate());
        Assert.True(editor.RotationChanged);
        Assert.False(editor.PlanningChanged);
        var (days, goesOn) = editor.DaysChanged();
        Assert.Equal(new[] { today.AddDays(-30), today.AddDays(-29) }, days);
        Assert.False(goesOn);
        Assert.True((await editor.SaveAsync(Amel)).Ok);

        var teams = site.Settings.TeamRotation;
        Assert.Equal(new[] { today.AddDays(-60), today.AddDays(-28) }, teams.Earlier!.Select(e => e.Until));
        // The Nuit of the last day before is still the old team at 05:59.
        Assert.Equal("D D D A", Nights(teams, today.AddDays(-31), 4));
        var schedule = new TeamScheduleService(site.Settings);
        Assert.Equal("D", schedule.GetCurrentTeam(today.AddDays(-28).AddHours(5).AddMinutes(59)));
        Assert.Equal("C", schedule.GetCurrentTeam(today.AddDays(-28).AddHours(6)));
        Assert.Equal("C C", Nights(teams, today.AddDays(-62), 2));
        Assert.Contains(await app.AuditAsync(), e => e.Target == "Rotation des équipes"
            && e.OldValue!.StartsWith($"depuis le {today.AddDays(-30):dd/MM/yyyy}") && e.NewValue!.StartsWith($"depuis le {today.AddDays(-28):dd/MM/yyyy}"));

        // A new planning cannot start before one already worked either.
        editor.RotationStart = editor.RotationStart.AddDays(1);
        editor.AddRosterDay();
        editor.Roster[^1].Matin = 0;
        editor.RotationFrom = today.AddDays(-40);
        Assert.Equal(SettingsTab.Equipes, editor.Validate());
    }

    [Fact]
    public async Task A_rotation_to_come_is_cancelled_for_good()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new SharedSettingsTests.Site(app, live);
        var editor = await site.OpenAsync();
        var from = editor.RotationFrom.AddDays(9);
        var expected = Nights(site.Settings.TeamRotation, from.AddDays(-2), 20);
        Assert.False(editor.CanCancelRotation);
        editor.RotationStart = editor.RotationStart.AddDays(2);
        editor.RotationFrom = from;
        Assert.True((await editor.SaveAsync(Amel)).Ok);
        Assert.NotEqual(expected, Nights(site.Settings.TeamRotation, from.AddDays(-2), 20));

        // Brought forward: from the new day on.
        editor = await site.OpenAsync();
        Assert.Equal((from, from), (editor.SavedFrom, editor.RotationFrom));
        editor.SavedFrom = from.AddDays(-4);
        Assert.Null(editor.Validate());
        Assert.True((await editor.SaveAsync(Amel)).Ok);
        Assert.Equal(from.AddDays(-4), site.Settings.TeamRotation.LastStart());

        Assert.True(editor.CanCancelRotation);
        editor.CancelRotation();
        Assert.True(editor.HasChanges);
        Assert.False(editor.PlanningChanged);
        Assert.True(editor.DaysChanged().GoesOn);
        editor.KeepRotation();
        Assert.False(editor.HasChanges);
        editor.CancelRotation();
        Assert.True((await editor.SaveAsync(Amel)).Ok);
        Assert.Equal(expected, Nights(site.Settings.TeamRotation, from.AddDays(-2), 20));
        Assert.Null(site.Settings.TeamRotation.LastStart());
        Assert.Equal(3, (await app.AuditAsync()).Count(e => e.Target == "Rotation des équipes"));

        // Not brought back by the settings another process still holds.
        var other = new SharedSettingsTests.Site(app, live);
        other.Settings.TeamRotation.Earlier = other.Settings.TeamRotation.EarlierBefore(from);
        await other.Sync.PullAsync();
        Assert.Equal(expected, Nights(other.Settings.TeamRotation, from.AddDays(-2), 20));
        Assert.False((await site.OpenAsync()).HasChanges);
    }

    [Fact]
    public async Task A_correction_is_not_put_back_on_a_rotation_somebody_else_changed()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new SharedSettingsTests.Site(app, live);
        var first = await site.OpenAsync();
        first.RotationStart = first.RotationStart.AddDays(2);
        await first.SaveAsync(Amel);

        var (mine, theirs) = (await site.OpenAsync(), await site.OpenAsync());
        var day = theirs.SavedFrom!.Value;
        mine.CancelRotation();
        theirs.StopThreshold = "9";
        await theirs.SaveAsync(Amel);
        // Something else was saved: the cancellation holds.
        var refused = await mine.SaveAsync(Amel);
        await mine.ReapplyAsync(refused.Conflict!);
        Assert.True(mine.RotationCancelled);
        Assert.Null(mine.RotationNotice);

        theirs.SavedFrom = day.AddDays(3);
        await theirs.SaveAsync(Amel);
        refused = await mine.SaveAsync(Amel);
        await mine.ReapplyAsync(refused.Conflict!);
        Assert.False(mine.RotationChanged);
        Assert.NotNull(mine.RotationNotice);
        Assert.Equal(day.AddDays(3), mine.SavedFrom);
    }

    // The window « Paramètres modifiés entre-temps » and the journal.
    [Fact]
    public void Only_the_date_is_said_when_only_the_date_of_a_rotation_changed()
    {
        static (string Before, string After) Text(TeamRotationSettings a, TeamRotationSettings b) => SharedSettingsChanges.RotationText(a, b, a.TeamNames);
        var saved = Changed().TeamRotation;
        Assert.Equal(("", ""), Text(saved, Changed().TeamRotation));

        // Another date for the last one.
        var moved = Changed().TeamRotation;
        moved.Earlier![0].Until = From.AddDays(1);
        var text = Text(saved, moved);
        Assert.EndsWith("10/12/2026", text.Before);
        Assert.EndsWith("11/12/2026", text.After);
        Assert.DoesNotContain("J1", text.Before + text.After);
        Assert.DoesNotContain("jour 1", text.Before + text.After);

        // Another day 1.
        var shifted = Changed().TeamRotation;
        shifted.RotationStartDate = saved.RotationStartDate.AddDays(2);
        text = Text(saved, shifted);
        Assert.StartsWith("jour 1 le ", text.Before);
        Assert.NotEqual(text.Before, text.After);
        Assert.DoesNotContain("J1", text.Before + text.After);

        // The same teams from another day 1, as the page saves it: dates only.
        var next = Changed().TeamRotation;
        next.Earlier = next.EarlierBefore(From.AddDays(10));
        next.RotationStartDate = next.RotationStartDate.AddDays(1);
        text = Text(saved, next);
        Assert.Contains("20/12/2026", text.After);
        Assert.DoesNotContain("J1", text.Before + text.After);

        // Other teams: they are written.
        var other = Changed().TeamRotation;
        other.Pattern = Always(2, 2, 2);
        text = Text(saved, other);
        Assert.Contains("J1 D/A/B", text.Before);
        Assert.Contains("J1 C/C/C", text.After);
    }
}
