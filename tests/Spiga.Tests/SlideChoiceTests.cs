using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels.Slides;
using Xunit;

namespace Spiga.Tests;

// « Mes diapositives »: each account's own choice of dashboard slides.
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

    [Fact]
    public async Task The_choice_is_kept_per_account()
    {
        Assert.Empty(await _deck.HiddenSlidesAsync(Viewer(1)));
        await _deck.SaveHiddenSlidesAsync(Viewer(1), All, new[] { "machine:PC01" });

        Assert.Equal(new[] { "machine:PC01" }, await _deck.HiddenSlidesAsync(Viewer(1)));
        Assert.Empty(await _deck.HiddenSlidesAsync(Viewer(2)));
    }

    [Fact]
    public async Task At_least_one_slide_stays_and_a_slide_not_listed_now_stays_left_out()
    {
        await Assert.ThrowsAsync<RuleViolationException>(() => _deck.SaveHiddenSlidesAsync(Viewer(1), All, All.Select(s => s.Key).ToList()));

        await _deck.SaveHiddenSlidesAsync(Viewer(1), All, new[] { "machine:PL01" });
        await _deck.SaveHiddenSlidesAsync(Viewer(1), All.Take(2).ToList(), new[] { "machine:PC02" });
        Assert.Equal(new[] { "machine:PC02", "machine:PL01" }, (await _deck.HiddenSlidesAsync(Viewer(1))).Order());
    }

    [Fact]
    public async Task A_hall_screen_or_an_account_without_the_dashboard_chooses_nothing()
    {
        foreach (var actor in new[] { ScreenAccount.Create(new AppSettings()), Account(3) })
        {
            Assert.False(DashboardDeckService.CanChooseSlides(actor));
            Assert.Empty(await _deck.HiddenSlidesAsync(actor));
            await Assert.ThrowsAsync<AccessDeniedException>(() => _deck.SaveHiddenSlidesAsync(actor, All, new[] { "machine:PC01" }));
        }
    }

    [Fact]
    public void The_choice_narrows_the_deck_but_never_empties_the_screen()
    {
        Assert.Equal(new[] { "machine:PC02" },
            DashboardDeckService.Choose(All.Take(2).ToList(), All, new HashSet<string> { "machine:PC01" }).Select(s => s.Key));
        // Filtered to slides left out: nothing, as the filters say.
        Assert.Empty(DashboardDeckService.Choose(All.Take(1).ToList(), All, new HashSet<string> { "machine:PC01" }));
        // Every slide left out (the chosen ones are gone): all are shown.
        Assert.Equal(3, DashboardDeckService.Choose(All, All, All.Select(s => s.Key).ToHashSet()).Count);
    }
}
