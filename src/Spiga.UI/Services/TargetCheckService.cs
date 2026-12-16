using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// A machine set on a target that is not in Paramètres › Cadences, or whose
// packs weigh something else (Run.ByWeight), for the screens: what is accepted, what the packs suggest, what this account may do.
public sealed record TargetAlert(PlantMachine Machine, TargetRun Run, IReadOnlyList<double> Accepted)
{
    // The accepted target the packs weigh (within 10 %), or null.
    public double? Suggested { get; init; }
    // The packs do weigh what the machine is set on: the target is right,
    // the list is missing it.
    public bool SuggestAdd { get; init; }
    public bool CanChoose { get; init; }
    public bool CanAdd { get; init; }

    public string Href => "production/cibles?cible=" + Uri.EscapeDataString(Run.Key);
    public string Title => Run is { ByWeight: true, MeasuredWeight: { } w }
        ? $"{Machine.Name} : cible {TargetCheckService.Grams(Run.Received)} non conforme au poids mesuré ({TargetCheckService.Grams(Math.Round(w)).Replace(' ', '\u00A0')})"
        : $"{Machine.Name} : cible {TargetCheckService.Grams(Run.Received)} non enregistrée";
    // What the packs weigh, when the title doesn't say it.
    public string WeightText => Run.ByWeight ? "" : Run.MeasuredWeight is { } w
        ? $" · poids moyen mesuré : {TargetCheckService.Grams(Math.Round(w))}" : " · poids mesuré inconnu";
    public string AcceptedText => Accepted.Count == 0 ? "aucune cible enregistrée pour cette machine"
        : "cibles acceptées : " + string.Join(", ", Accepted.Select(TargetCheckService.Grams));
}

public sealed record TargetChoiceRow(PlantMachine Machine, TargetChoice Choice, bool CanCancel);

// « Cibles à vérifier »: who may see, choose and add. The accepted targets
// are the rows of Paramètres › Cadences; choosing among them is
// Perm.CibleChoisir on that machine, adding one is Perm.ParametresPoste over
// the whole plant, as the Paramètres page itself.
public sealed class TargetCheckService(
    IDbConnectionFactory production, AppDbOptions appDb, AppSettings settings, SettingsService settingsService, SharedSettingsSync shared,
    PlantData plant, IAuditLog audit, TimeProvider clock, ClientInfo client)
{
    public static readonly string Permission = Perm.View(Modules.Conditionnement);

    // How far a choice stays listed, to be cancelled.
    public static readonly TimeSpan RecentFor = TimeSpan.FromDays(14);

    // Packs this close to a target (relative) are taken as made at it.
    private const double CloseEnough = 0.10;

    public static string Grams(double g) => g.ToString("#,##0.#", Fmt.French) + " g";

    public static bool CanAdd(Actor actor) => actor.CanEverywhere(Perm.ParametresPoste);

    public static bool CanChoose(Actor actor, PlantMachine machine)
        => actor.Allows(Perm.CibleChoisir, machine.Sector, machine.Id) || CanAdd(actor);

    // The targets to check on the machines the account sees. only: its
    // « Mes machines » (empty = all). fresh: read again now.
    public async Task<List<TargetAlert>> AlertsAsync(Actor actor, IReadOnlyCollection<string>? only = null, bool fresh = false)
    {
        if (!actor.Can(Permission))
            return new List<TargetAlert>();
        var runs = await Repository(actor).GetTargetRunsAsync(fresh);
        if (runs.Count == 0)
            return new List<TargetAlert>();
        var machines = (await plant.MachinesFor(actor, Permission, null)).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var kept = only is { Count: > 0 } && only.Any(machines.ContainsKey) ? only.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        return runs
            .Where(r => machines.ContainsKey(r.MachineId) && (kept == null || kept.Contains(r.MachineId)))
            .Select(r => Describe(actor, machines[r.MachineId], r))
            .ToList();
    }

    private TargetAlert Describe(Actor actor, PlantMachine machine, TargetRun run)
    {
        var accepted = settings.AcceptedTargets(machine.Id);
        var (suggested, add) = Suggest(settings, machine.Id, run);
        return new TargetAlert(machine, run, accepted)
        {
            Suggested = suggested,
            SuggestAdd = add,
            CanChoose = CanChoose(actor, machine),
            CanAdd = CanAdd(actor),
        };
    }

    // What the measured weight points to: an accepted target, or the one
    // received (then missing from the list). Nothing close: no suggestion.
    // Run.ByWeight: the one received is accepted and is not it.
    public static (double? Accepted, bool Add) Suggest(AppSettings settings, string machineId, TargetRun run)
    {
        if (run.MeasuredWeight is not { } measured)
            return (null, false);
        double Gap(double target, double tare) => Math.Abs(measured - tare - target) / target;
        var best = settings.AcceptedTargets(machineId)
            .Where(t => !run.ByWeight || !TargetRun.Same(t, run.Received))
            .Select(t => (Target: t, Gap: Gap(t, settings.FindTare(machineId, t))))
            .Where(t => t.Gap <= CloseEnough)
            .OrderBy(t => t.Gap)
            .Select(t => ((double Target, double Gap)?)t)
            .FirstOrDefault();
        if (run.ByWeight)
            return (best?.Target, best == null);
        var own = Gap(run.Received, 0);
        return own <= CloseEnough && (best == null || own < best.Value.Gap) ? (null, true) : (best?.Target, false);
    }

    public async Task<List<TargetChoiceRow>> RecentAsync(Actor actor)
    {
        if (!actor.Can(Permission))
            return new List<TargetChoiceRow>();
        var choices = await Repository(actor).GetTargetChoicesAsync(clock.GetLocalNow().DateTime - RecentFor);
        var machines = (await plant.MachinesFor(actor, Permission, null)).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        return choices.Where(c => machines.ContainsKey(c.MachineId))
            .Select(c => new TargetChoiceRow(machines[c.MachineId], c, CanChoose(actor, machines[c.MachineId])))
            .ToList();
    }

    // The machine was really on this accepted target (the one received, when
    // the packs weigh something else and it is right all the same).
    public async Task ChooseAsync(Actor actor, string key, double chosen)
    {
        var alert = await FindAsync(actor, key);
        if (!alert.CanChoose)
            throw new AccessDeniedException($"Votre compte ne peut pas choisir la cible de {alert.Machine.Name}.");
        if (!alert.Accepted.Any(t => TargetRun.Same(t, chosen)))
            throw new RuleViolationException($"{Grams(chosen)} n'est pas une cible acceptée pour {alert.Machine.Name}.");
        await SaveChoiceAsync(actor, alert, chosen);
    }

    // A target missing from Paramètres › Cadences, added for this machine.
    // When it is not the one received, the run also counts at it.
    public async Task AddAsync(Actor actor, string key, double weight, double rate, double tare)
    {
        if (!CanAdd(actor))
            throw new AccessDeniedException("Ajouter une cible demande le droit « Modifier les paramètres du poste ».");
        if (weight is < 1 or > 20_000)
            throw new RuleViolationException("Donnez la cible en grammes (500 pour un sac de 500 g).");
        if (rate is <= 0 or > 300)
            throw new RuleViolationException("Donnez la cadence en sacs par minute (entre 1 et 300).");
        if (tare < 0 || tare >= weight)
            throw new RuleViolationException("Le sachet vide doit peser moins que la cible.");
        var alert = await FindAsync(actor, key);
        var machineId = alert.Machine.Id;

        // On top of what the other PCs last saved, as Paramètres does.
        await shared.PullAsync();
        if (settings.NominalRates.Any(r => r.MachineId == machineId && TargetRun.Same(r.WeightGrams, weight)))
            throw new RuleViolationException($"{Grams(weight)} est déjà dans la liste de {alert.Machine.Name}.");
        var before = SharedSettings.Serialize(settings);
        settings.NominalRates = settings.NominalRates
            .Append(new NominalRateEntry { MachineId = machineId, WeightGrams = weight, RatePerMinute = rate, TareGrams = tare })
            .ToList();
        var saved = await shared.PushAsync(before);
        if (saved.Outcome != SharedSaveOutcome.Saved)
            throw new RuleViolationException("Cible non ajoutée : " + (saved.Message.Length > 0 ? saved.Message : "réessayez."));
        settingsService.Save(settings);
        await audit.WriteAsync(new AuditEntry
        {
            At = clock.GetLocalNow().DateTime, UserLogin = actor.Login, Module = Modules.Parametres, Action = AuditActions.TargetAdded,
            Target = machineId, NewValue = $"{Grams(weight)} · {Fmt.Num(rate, 1)} sacs/min · sachet vide {Grams(tare)}", Workstation = client.Workstation,
        });
        DashboardDeckService.ForgetFigures();
        if (alert.Run.ByWeight || !settings.IsAcceptedTarget(machineId, alert.Run.Received))
            await SaveChoiceAsync(actor, alert, weight);
    }

    // A wrong choice: the target is to be checked again.
    public async Task CancelAsync(Actor actor, TargetChoiceRow row)
    {
        if (!CanChoose(actor, row.Machine))
            throw new AccessDeniedException($"Votre compte ne peut pas choisir la cible de {row.Machine.Name}.");
        if (!await Repository(actor).CancelTargetChoiceAsync(row.Choice, Author(actor)))
            throw new RuleViolationException("Ce choix a déjà été annulé.");
        DashboardDeckService.ForgetFigures();
    }

    private async Task<TargetAlert> FindAsync(Actor actor, string key)
        => (await AlertsAsync(actor, fresh: true)).FirstOrDefault(a => a.Run.Key == key)
           ?? throw new RuleViolationException("Cette cible n'est plus à vérifier : quelqu'un l'a peut-être déjà choisie ou ajoutée.");

    private async Task SaveChoiceAsync(Actor actor, TargetAlert alert, double chosen)
    {
        if (!await Repository(actor).ChooseTargetAsync(alert.Run, chosen, Author(actor)))
            throw new RuleViolationException("Quelqu'un vient de choisir la cible de cette machine.");
        DashboardDeckService.ForgetFigures();
    }

    private ChangeAuthor Author(Actor actor) => new(actor.Login, actor.DisplayName, client.Workstation);

    private ProductionRepository Repository(Actor actor) => ScopedData.For(actor, Permission, production, appDb, settings).Production;
}
