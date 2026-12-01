using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels.Slides;
using Xunit;

namespace Spiga.Tests;

// « Mes diapositives »: the slides, order and durations of an account or
// of a hall screen, the plant's left as they are.
public sealed class SlideChoiceTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly DashboardDeckService _deck;

    private static readonly List<SlideDescriptor> All = new[] { "PC01", "PC02", "PL01" }
        .Select(id => (SlideDescriptor)new MachineSlideDescriptor("S", id)).ToList();

    public SlideChoiceTests()
    {
        var settings = new AppSettings();
        _deck = new DashboardDeckService(_app.AppData, _app.Options, settings, new TeamScheduleService(settings), _app.Clock, _app.Settings);
    }

    public void Dispose() => _app.Dispose();

    private static Actor Account(int id, params string[] permissions)
    {
        var role = new Role { Code = "r", Name = "R", Permissions = new PermissionSet(permissions) };
        return new Actor(new AppUser { Id = id, Login = "u" + id, DisplayName = "U" },
            new[] { new Actor.Grant(role, new RoleAssignment { RoleName = "R", Scope = DataScope.Everything }) });
    }

    private static Actor Viewer(int id) => Account(id, Perm.View(Modules.Conditionnement), Perm.TableauDetaille);

    private static SlideSetting Set(string id, bool on = true, int? seconds = null) => new() { Key = "machine:" + id, Enabled = on, DurationSeconds = seconds };

    private static IEnumerable<string> Keys(IEnumerable<SlideDescriptor> slides) => slides.Select(s => s.Key["machine:".Length..]);

    [Fact]
    public async Task Each_account_and_each_hall_screen_keeps_its_own_choice()
    {
        var screen = ScreenAccount.Create(new AppSettings());
        var mine = SlideChoice.Of(All, new[] { Set("PL01"), Set("PC01", false), Set("PC02") }, new());
        await _deck.SaveSlideChoiceAsync(Viewer(1), "PC-A", "tv", mine);
        await _deck.SaveSlideChoiceAsync(screen, "PC-A", "tv", SlideChoice.Of(All, new[] { Set("PC02"), Set("PC01"), Set("PL01") }, new()));

        // The account's, whatever the PC.
        var read = await _deck.SlideChoiceAsync(Viewer(1), "PC-B", "kiosk");
        Assert.True(read.Same(mine));
        Assert.Equal(new[] { "PL01", "PC02" }, Keys(read.Apply(All, All)));
        // The screen's, for this window of this PC.
        Assert.Equal(new[] { "PC02", "PC01", "PL01" }, Keys((await _deck.SlideChoiceAsync(screen, "pc-a", "tv")).Apply(All, All)));
        foreach (var other in new[] { await _deck.SlideChoiceAsync(Viewer(2), "PC-A", "tv"), await _deck.SlideChoiceAsync(screen, "PC-A", "kiosk"),
                     await _deck.SlideChoiceAsync(screen, "PC-B", "tv") })
            Assert.Equal(Keys(All), Keys(other.Apply(All, All)));
    }

    [Fact]
    public async Task An_account_without_the_dashboard_chooses_nothing()
        => await Assert.ThrowsAsync<AccessDeniedException>(() => _deck.SaveSlideChoiceAsync(Account(3), "PC-A", "tv", new SlideChoice()));

    [Fact]
    public void The_plants_order_is_followed_until_the_slides_are_moved()
    {
        var choice = SlideChoice.Of(All, new[] { Set("PC01"), Set("PC02", false), Set("PL01", true, 40) }, new());
        Assert.False(choice.Ordered);
        // Paramètres > Affichage changed afterwards.
        Assert.Equal(new[] { "PL01", "PC01" }, Keys(choice.Apply(All.AsEnumerable().Reverse().ToList(), All)));
        Assert.Equal(40, choice.SecondsOf("machine:PL01"));
        Assert.Null(choice.SecondsOf("machine:PC01"));
        // A machine added later shows up.
        var more = All.Append(new MachineSlideDescriptor("S", "NEW")).ToList();
        Assert.Contains("NEW", Keys(choice.Apply(more, more)));
    }

    [Fact]
    public void A_slide_not_listed_now_keeps_its_choice()
    {
        var before = SlideChoice.Of(All, new[] { Set("PC01"), Set("PC02"), Set("PL01", false) }, new());
        var after = SlideChoice.Of(All.Take(2).ToList(), new[] { Set("PC02"), Set("PC01") }, before);
        Assert.Equal(new[] { "PC02", "PC01" }, Keys(after.Apply(All, All)));
    }

    [Fact]
    public void At_least_one_slide_and_sensible_durations()
    {
        Assert.Throws<RuleViolationException>(() => SlideChoice.Of(All, All.Select(s => new SlideSetting { Key = s.Key, Enabled = false }).ToList(), new()));
        Assert.Throws<RuleViolationException>(() => SlideChoice.Of(All, new[] { Set("PC01", true, 2), Set("PC02"), Set("PL01") }, new()));
    }

    [Fact]
    public void A_screen_never_stays_empty_but_the_filters_may_leave_nothing()
    {
        var choice = new SlideChoice { Slides = { Set("PC01", false) } };
        Assert.Empty(choice.Apply(All.Take(1).ToList(), All));
        Assert.Single(choice.Apply(All.Take(1).ToList(), All.Take(1).ToList()));
    }
}
