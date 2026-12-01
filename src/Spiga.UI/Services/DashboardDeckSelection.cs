using Spiga.Core.Security;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.UI.Services;

// « Mes diapositives »: the slides an account left out of its own dashboard
// and Écran TV. The slides left out are kept, not those chosen: a machine
// added later shows up by itself.
public sealed class SlideChoice
{
    public List<string> Hidden { get; set; } = new();
}

public sealed partial class DashboardDeckService
{
    // A hall screen has no account (ScreenAccount): the plant's slides.
    public static bool CanChooseSlides(Actor actor) => actor.User.Id > 0 && actor.Can(Permission);

    public async Task<HashSet<string>> HiddenSlidesAsync(Actor actor)
        => CanChooseSlides(actor)
            ? (await store.GetAsync<SlideChoice>(SettingKeys.UserSlides(actor.User.Id)))?.Hidden.ToHashSet() ?? new()
            : new();

    // all = every slide the account may choose from. A slide left out that is
    // not listed now (machine switched off for a while) stays left out.
    public async Task<HashSet<string>> SaveHiddenSlidesAsync(Actor actor, IReadOnlyList<SlideDescriptor> all, IReadOnlyCollection<string> hidden)
    {
        if (!CanChooseSlides(actor))
            throw new AccessDeniedException("Ce compte ne peut pas choisir ses diapositives.");
        if (all.All(s => hidden.Contains(s.Key)))
            throw new RuleViolationException("Choisissez au moins une diapositive.");
        var listed = all.Select(s => s.Key).ToHashSet();
        var kept = (await HiddenSlidesAsync(actor)).Where(k => !listed.Contains(k)).Concat(hidden.Where(listed.Contains)).ToHashSet();
        await store.SetAsync(SettingKeys.UserSlides(actor.User.Id), new SlideChoice { Hidden = kept.Order().ToList() }, actor.Login);
        return kept;
    }

    // The choice applied to a (filtered) deck. All its slides gone from the
    // plant's deck (all): the choice is ignored, a screen never stays empty.
    public static List<SlideDescriptor> Choose(IReadOnlyList<SlideDescriptor> deck, IReadOnlyList<SlideDescriptor> all, IReadOnlySet<string> hidden)
        => (all.All(s => hidden.Contains(s.Key)) ? deck : deck.Where(s => !hidden.Contains(s.Key))).ToList();
}
