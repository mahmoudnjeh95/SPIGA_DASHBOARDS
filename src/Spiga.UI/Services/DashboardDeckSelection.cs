using Spiga.Core.Security;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.UI.Services;

// « Mes diapositives »: the slides, order and durations of one account, or of
// one hall screen (kiosk or TV window of a PC, without sign-in), on top of the
// plant's (Paramètres > Affichage) and without changing them.
public sealed class SlideChoice
{
    // The order is its own; false = the plant's, followed when it changes.
    public bool Ordered { get; set; }

    // A slide not listed (machine added since) is shown, right after the
    // slide it follows by default. Duration null = the plant's.
    public List<SlideSetting> Slides { get; set; } = new();

    public bool IsHidden(string key) => Slides.Any(s => s.Key == key && !s.Enabled);

    public int? SecondsOf(string key) => Slides.FirstOrDefault(s => s.Key == key)?.DurationSeconds;

    // Every slide of the deck in this order, those left out included.
    public List<SlideDescriptor> Arrange(List<SlideDescriptor> deck) => Ordered ? WebDeck.Arrange(deck, Slides) : deck;

    // The deck as shown. all = the deck without the page's filters: when none
    // of its slides is left, the choice is ignored, a screen never stays empty.
    public List<SlideDescriptor> Apply(List<SlideDescriptor> deck, IReadOnlyList<SlideDescriptor> all)
    {
        var arranged = Arrange(deck);
        return all.All(s => IsHidden(s.Key)) ? arranged : arranged.Where(s => !IsHidden(s.Key)).ToList();
    }

    public bool Same(SlideChoice other)
        => Ordered == other.Ordered && Slides.Select(s => (s.Key, s.Enabled, s.DurationSeconds))
            .SequenceEqual(other.Slides.Select(s => (s.Key, s.Enabled, s.DurationSeconds)));

    // plant = the slides in the plant's order; rows = the same as chosen.
    // before: its slides not listed now (machine switched off for a while)
    // keep what was chosen for when they come back.
    public static SlideChoice Of(IReadOnlyList<SlideDescriptor> plant, IReadOnlyList<SlideSetting> rows, SlideChoice before)
    {
        if (rows.All(r => !r.Enabled))
            throw new RuleViolationException("Choisissez au moins une diapositive.");
        if (rows.Any(r => r.DurationSeconds is < MinSeconds or > MaxSeconds))
            throw new RuleViolationException($"La durée d'une diapositive va de {MinSeconds} à {MaxSeconds} secondes.");
        var listed = rows.Select(r => r.Key).ToHashSet();
        var ordered = !rows.Select(r => r.Key).SequenceEqual(plant.Select(s => s.Key));
        var others = before.Slides.Where(s => !listed.Contains(s.Key));
        return new SlideChoice
        {
            Ordered = ordered,
            // The plant's order: only what differs from it.
            Slides = rows.Where(r => ordered || !r.Enabled || r.DurationSeconds != null).Concat(others).ToList(),
        };
    }

    public const int MinSeconds = 5;
    public const int MaxSeconds = 3600;
}

public sealed partial class DashboardDeckService
{
    // Where a choice is kept: with the account, or for a hall screen
    // (ScreenAccount) with its PC and window ("kiosk", "tv").
    private static string? ChoiceKey(Actor actor, string workstation, string screen)
    {
        if (!actor.Can(Permission))
            return null;
        if (actor.User.Id > 0)
            return SettingKeys.UserSlides(actor.User.Id);
        return actor.Login == ScreenAccount.Login && workstation.Length > 0 ? SettingKeys.ScreenSlides(workstation, screen) : null;
    }

    public async Task<SlideChoice> SlideChoiceAsync(Actor actor, string workstation, string screen)
        => ChoiceKey(actor, workstation, screen) is { } key ? await store.GetAsync<SlideChoice>(key) ?? new() : new();

    public async Task SaveSlideChoiceAsync(Actor actor, string workstation, string screen, SlideChoice choice)
    {
        var key = ChoiceKey(actor, workstation, screen) ?? throw new AccessDeniedException("Ce compte ne peut pas choisir ses diapositives.");
        await store.SetAsync(key, choice, actor.Login);
    }

    public double SecondsFor(SlideDescriptor slide, SlideChoice choice)
        => choice.SecondsOf(slide.Key) is { } own ? Math.Max(SlideChoice.MinSeconds, own) : SecondsFor(slide);
}
