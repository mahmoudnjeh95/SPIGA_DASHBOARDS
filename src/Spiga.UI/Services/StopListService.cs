using Spiga.Core.Security;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// Maintenance > Arrêts (web and desktop): the production stops per poste and
// team over a range of days (StopDetector), with the cause given in
// Qualification des arrêts, totals per team and the printable sheet each
// team fills in (StopSheetPdf). Same list as the former WPF page
// (StopsViewModel), read through repositories limited to the account's
// machines for the page's right; a team-bound account sees its team only.
public sealed class StopListService(
    IDbConnectionFactory production, AppDbOptions appDb, AppSettings settings, TeamScheduleService teams, TimeProvider clock)
{
    public static readonly string Permission = NativePages.Permission(NativePage.Stops);

    private DateTime Now => clock.GetLocalNow().DateTime;

    // The production day now (the night poste belongs to the day it started).
    public DateTime Today => Spiga.Core.Plant.Shifts.ProductionDate(Now);

    // A search may cover at most this many days (one query per search).
    public const int MaxDays = 92;

    public static string? TeamFor(Actor actor, string? chosen) => actor.Team ?? chosen;

    // Every team of the roster, and the stops outside it.
    public IReadOnlyList<string> Teams
        => teams.TeamNames.Contains(TeamScheduleService.NoTeam) ? teams.TeamNames : teams.TeamNames.Append(TeamScheduleService.NoTeam).ToList();

    // "Seuil : 5 min · pauses déduites : 10:00 (20 min), …"
    public string SettingsText
        => $"Seuil : {settings.StopThresholdMinutes} min · pauses planifiées déduites : {BreakSchedule.Describe(settings.PlannedBreaks)} (modifiables dans Paramètres)";

    // The account's active lines for this page, couscous first.
    public async Task<List<Machine>> MachinesAsync(Actor actor)
    {
        var (repository, _) = ScopedData.For(actor, Permission, production, appDb, settings);
        return (await repository.GetMachinesAsync())
            .Where(m => m.IsActive)
            .OrderBy(m => Spiga.Core.Plant.Sectors.All.ToList().IndexOf(m.Sector) is var i && i < 0 ? 99 : i).ThenBy(m => m.MachineId)
            .ToList();
    }

    // cancel: the page moved on (other days, line, or left): the read stops.
    public async Task<StopList> SearchAsync(Actor actor, StopsFilter filter, CancellationToken cancel = default)
    {
        var (from, to) = StopMatching.PostesOf(filter.From, filter.To);
        if ((to - from).TotalDays > MaxDays + 1)
            throw new RuleViolationException($"Choisissez au plus {MaxDays} jours.");
        var (repository, planning) = ScopedData.For(actor, Permission, production, appDb, settings);
        var all = await MachinesAsync(actor);
        var machines = filter.MachineId == null ? all : all.Where(m => m.MachineId == filter.MachineId).ToList();
        actor.Demand(Permission);
        var team = TeamFor(actor, filter.Team);
        if (machines.Count == 0)
            return new StopList(new(), new(), from, to);

        var names = machines.ToDictionary(m => m.MachineId, m => m.MachineName);
        // Production database down: the stops given a cause still show.
        List<ProductionStop> detected;
        string? error = null;
        try
        {
            var segments = await repository.GetLineSegmentsAsync(names.Keys.ToList(), from, to, cancel);
            detected = StopDetector.Detect(segments, from, to, settings, teams, names);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Log("Arrêts : base de production illisible : " + ex.Message);
            detected = new();
            error = "Base de production injoignable : seuls les arrêts saisis dans Qualification des arrêts sont listés.";
        }
        var stops = StopMatching.WithQualifications(detected, await QualificationsAsync(planning, names, from, to), names, from, to)
            .Where(s => (team == null || s.Team == team) && StopRules.Sees(actor, Permission, s.Team))
            .ToList();
        await ExplainAsync(planning, stops, from, to);
        // A panne declared by hand: without the planned breaks too, as a detected stop.
        var breaks = BreakSchedule.DayWindows(settings.PlannedBreaks);
        foreach (var s in stops.Where(s => !detected.Contains(s)))
            s.BreakMinutes = BreakSchedule.OverlapMinutes(breaks, s.Start, s.End);
        return Narrow(new StopList(stops, TeamStopTotal.Of(stops), from, to, error), actor, filter);
    }

    // The poste and team of the filter applied to a list already read (the
    // page changes them without reading the production database again).
    public static StopList Narrow(StopList list, Actor actor, StopsFilter filter)
    {
        var team = TeamFor(actor, filter.Team);
        var stops = list.Stops
            .Where(s => filter.ShiftId == null || s.ShiftId == filter.ShiftId)
            .Where(s => team == null || s.Team == team)
            .Where(filter.About)
            .ToList();
        return list with { Stops = stops, Teams = TeamStopTotal.Of(stops) };
    }

    // The right behind the button « Fiche des arrêts (PDF) ».
    public static readonly string ExportPermission = NativePages.ExportPermission(NativePage.Stops)!;

    // The sheet of the stops shown, one page per poste and team. Refused as a
    // whole when one of them is not the account's to see or to export
    // (another team, another line): checked here, whatever the page sends.
    public async Task<byte[]> SheetAsync(Actor actor, IReadOnlyList<ProductionStop> stops, IProgress<int>? progress = null)
    {
        actor.Demand(Permission);
        actor.Demand(ExportPermission);
        var (seen, exported) = (actor.MachineRuleFor(Permission), actor.MachineRuleFor(ExportPermission));
        var sectors = seen == null && exported == null ? null : (await MachinesAsync(actor)).ToDictionary(m => m.MachineId, m => m.Sector);
        bool Line(string id) => sectors == null || sectors.TryGetValue(id, out var sector)
            && (seen?.Allows(id, sector) ?? true) && (exported?.Allows(id, sector) ?? true);
        if (stops.FirstOrDefault(s => !Line(s.MachineId) || !StopRules.Sees(actor, Permission, s.Team) || !StopRules.Sees(actor, ExportPermission, s.Team)) is { } foreign)
            throw new AccessDeniedException($"L'arrêt de {foreign.MachineName} du {foreign.Start:dd/MM HH:mm} ({foreign.Team}) n'est pas dans votre périmètre : "
                                            + "la fiche ne contient que les arrêts que vous pouvez voir.");
        return StopSheetPdf.Build(stops, settings, Now, progress);
    }

    // The stops without a cause that a planned slot explains, by the rule of
    // Qualification, Statistiques and the live screens.
    private async Task ExplainAsync(PlanningRepository planning, List<ProductionStop> stops, DateTime from, DateTime to)
    {
        try
        {
            var slots = await planning.GetEventsAsync(from, to);
            var refused = await planning.GetRefusalsAsync(from, to);
            foreach (var s in stops.Where(s => s.Qualification == null))
                s.Slot = StopRules.SlotOf(s.MachineId, s.Start, s.End, s.IsLive, slots, Now, refused);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Arrêts : créneaux planifiés illisibles : " + ex.Message);
        }
    }

    // The causes given to these machines' stops; none (and a log line) if
    // they can't be read, the stops still show.
    private static async Task<List<StopQualification>> QualificationsAsync(PlanningRepository planning, IReadOnlyDictionary<string, string> names,
        DateTime from, DateTime to)
    {
        try
        {
            return (await planning.GetQualificationsAsync(from.AddHours(-1), to.AddHours(1)))
                .Where(q => names.ContainsKey(q.MachineId))
                .ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Arrêts : causes des arrêts illisibles : " + ex.Message);
            return new();
        }
    }
}

// Days (both included, any order), one line or all, one poste (1-3) or all, one team or all.
// From a bar of Statistiques des arrêts: one cause (its label) or component, as counted there; pannes only.
public sealed record StopsFilter(DateTime From, DateTime To, string? MachineId = null, int? ShiftId = null, string? Team = null,
    string? Cause = null, string? Component = null, bool PannesOnly = false)
{
    public bool IsAbout => Cause != null || Component != null || PannesOnly;

    public bool About(ProductionStop s)
        => (Cause == null || s.Qualification != null && StopCauses.Label(s.Qualification.CauseCode) == Cause)
           && (Component == null || string.Equals(s.Qualification?.Component?.Trim(), Component, StringComparison.OrdinalIgnoreCase))
           && (!PannesOnly || s.Qualification?.IsPanne == true);

    // "cause « Réglage »", "composant « Capteur », pannes seulement"
    public string AboutText => string.Join(", ", new[]
        { Cause == null ? null : $"cause « {Cause} »", Component == null ? null : $"composant « {Component} »", PannesOnly ? "pannes seulement" : null }.OfType<string>());
}

public sealed record StopList(List<ProductionStop> Stops, List<TeamStopTotal> Teams, DateTime From, DateTime To, string? ProductionError = null)
{
    public double NetMinutes => Stops.Sum(s => s.NetMinutes);
}
