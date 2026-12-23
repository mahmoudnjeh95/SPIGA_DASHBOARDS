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
        Assert.Contains($"depuis le {day:dd/MM/yyyy}", audit.NewValue);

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
}
