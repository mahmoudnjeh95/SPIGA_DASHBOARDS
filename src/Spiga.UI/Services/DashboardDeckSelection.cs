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

    // « Mes machines »: the machines this account (screen) shows, its
    // slides, lines, plant figures and stop pop-up worked out over them
    // alone. Empty = every machine the account may see (and those added
    // later). An id no longer offered (scope narrowed, machine removed) is
    // ignored; none left = every machine, a screen never stays empty.
    public List<string> Machines { get; set; } = new();

    // The stop ticker of the machine slides; false = not shown here.
    public bool ShowTicker { get; set; } = true;

    // The machines shown out of those the account may see (same order).
    public List<Machine> MachinesOf(IReadOnlyList<Machine> offered)
    {
        if (Machines.Count == 0)
            return offered.ToList();
        var chosen = offered.Where(m => Machines.Contains(m.MachineId, StringComparer.OrdinalIgnoreCase)).ToList();
        return chosen.Count == 0 ? offered.ToList() : chosen;
    }

    // Fewer machines than the account may see: plant slides say « sélection ».
    public bool Narrows(IReadOnlyList<Machine> offered) => MachinesOf(offered).Count < offered.Count;

    // The machines ticked, as kept: every one offered = empty (all, new ones too).
    public static List<string> MachinesKept(IReadOnlyList<Machine> offered, IEnumerable<string> ticked)
    {
        var set = ticked.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = offered.Where(m => set.Contains(m.MachineId)).Select(m => m.MachineId).ToList();
        if (chosen.Count == 0)
            throw new RuleViolationException("Choisissez au moins une machine.");
        return chosen.Count == offered.Count ? new List<string>() : chosen;
    }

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
        => Ordered == other.Ordered && ShowTicker == other.ShowTicker
           && Machines.SequenceEqual(other.Machines, StringComparer.OrdinalIgnoreCase)
           && Slides.Select(s => (s.Key, s.Enabled, s.DurationSeconds))
            .SequenceEqual(other.Slides.Select(s => (s.Key, s.Enabled, s.DurationSeconds)));

    // plant = the slides in the plant's order; rows = the same as chosen.
    // before: its slides not listed now (machine switched off for a while)
    // keep what was chosen for when they come back.
    // machines / showTicker: « Mes machines » and the ticker (null = as before).
    public static SlideChoice Of(IReadOnlyList<SlideDescriptor> plant, IReadOnlyList<SlideSetting> rows, SlideChoice before,
        List<string>? machines = null, bool? showTicker = null)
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
            Machines = machines ?? before.Machines.ToList(),
            ShowTicker = showTicker ?? before.ShowTicker,
        };
    }

    public const int MinSeconds = 5;
    public const int MaxSeconds = 3600;
}

// What « Mes diapositives » gives back: the slides it offered (for the
// machines ticked), the rows as set, the machines kept (empty = all) and the
// ticker. Turned into a SlideChoice by SlideChoice.Of.
public sealed record SlidePickResult(List<SlideDescriptor> Plant, List<SlideSetting> Rows, List<string> Machines, bool ShowTicker)
{
    public SlideChoice ChoiceAfter(SlideChoice before) => SlideChoice.Of(Plant, Rows, before, Machines, ShowTicker);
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
        await CheckMachinesAsync(actor, choice);
        await store.SetAsync(key, choice, actor.Login);
    }

    // « Mes machines » never goes past what the account may see.
    private async Task CheckMachinesAsync(Actor actor, SlideChoice choice)
    {
        if (choice.Machines.Count == 0)
            return;
        var offered = (await MachinesAsync(actor)).Select(m => m.MachineId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (choice.Machines.Any(id => !offered.Contains(id)))
            throw new AccessDeniedException("Une machine choisie n'est pas visible pour ce compte.");
    }

    // An account's choice set by an administrator (Accès > compte > Écran):
    // the account's own key, written in the administrator's name. The
    // caller checks the administrator may manage the account.
    public async Task<SlideChoice> SlideChoiceOfAsync(Actor account)
        => account.User.Id > 0 && account.Can(Permission)
            ? await store.GetAsync<SlideChoice>(SettingKeys.UserSlides(account.User.Id)) ?? new()
            : new();

    public async Task SaveSlideChoiceOfAsync(Actor account, SlideChoice choice, string by)
    {
        if (account.User.Id <= 0 || !account.Can(Permission))
            throw new AccessDeniedException("Ce compte n'a pas le tableau de bord : pas d'écran à régler.");
        await CheckMachinesAsync(account, choice);
        await store.SetAsync(SettingKeys.UserSlides(account.User.Id), choice, by);
    }

    public double SecondsFor(SlideDescriptor slide, SlideChoice choice)
        => choice.SecondsOf(slide.Key) is { } own ? Math.Max(SlideChoice.MinSeconds, own) : SecondsFor(slide);
}
