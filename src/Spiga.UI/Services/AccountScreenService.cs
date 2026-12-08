using Spiga.Core.Security;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.ViewModels.Slides;
using SpigaDashboards.App.ViewModels;

namespace Spiga.UI.Services;

// Accès > compte > « Écran » : an administrator sets the machines and slides
// of an account (a TV account, typically) without signing in on its screen.
// The same choice the account makes itself with « Mes diapositives »: the
// last one saved, by either, is the one shown.
public sealed class AccountScreenService(DashboardDeckService deck, AccessAdminService admin, AuthService auth, ScreenDocumentService documents)
{
    // Account = the account as it signs in (its roles and scope today);
    // Machines = every machine it may see; Choice = its saved choice.
    public sealed record AccountScreen(Actor Account, List<Machine> Machines, bool HasDocument, SlideChoice Choice)
    {
        // The slides offered for these machines (no page filter), plant order.
        public List<SlideDescriptor> DeckFor(DashboardDeckService deck, IReadOnlyList<Machine> machines)
            => deck.Deck(machines, new DashboardFilter(), HasDocument, machines.Count < Machines.Count);
    }

    // Null: the account has no current role, or no dashboard to set.
    public async Task<AccountScreen?> LoadAsync(Actor by, AppUser user)
    {
        await DemandAsync(by, user);
        if (await auth.BuildActorAsync(user) is not { } account || !account.Can(DashboardDeckService.Permission))
            return null;
        var machines = await deck.MachinesAsync(account);
        var hasDocument = await documents.HasDocumentAsync();
        return new AccountScreen(account, machines, hasDocument, await deck.SlideChoiceOfAsync(account));
    }

    public async Task SaveAsync(Actor by, AppUser user, SlideChoice choice)
    {
        await DemandAsync(by, user);
        var account = await auth.BuildActorAsync(user) ?? throw new RuleViolationException("Ce compte n'a aucun rôle en cours.");
        await deck.SaveSlideChoiceOfAsync(account, choice, by.Login);
    }

    private async Task DemandAsync(Actor by, AppUser user)
    {
        if (!await admin.CanManageAsync(by, user))
            throw new AccessDeniedException("Vous ne gérez pas ce compte.");
    }
}
