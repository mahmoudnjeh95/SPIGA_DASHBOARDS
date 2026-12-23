using Spiga.Core;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Services;

public enum MachineRunState { Running, Stopped, Planned, NoData }

// What a machine is doing right now, in the same words and colours on every
// screen: « En marche », « À l'arrêt », « Arrêt planifié », « Sans données »
// (component MachineStateTag). A stop inside a slot of the Planification, or
// qualified with a planned cause, is planned: never a fault, never red.
public sealed record MachineStatus(MachineRunState State, OngoingStop? Stop = null, DateTime? LastData = null)
{
    // state: PlantData.StateAsync; stop: this machine in
    // PlantData.OngoingStopsAsync (null: none). The planned stop comes first:
    // a machine switched off for a planned cleaning is not « sans données »,
    // nor is one switched off for a cause somebody gave (panne). Standing
    // still in a planned break is planned too.
    public static MachineStatus Of(MachineState? state, OngoingStop? stop)
    {
        var last = state?.LastData is { Year: > 1 } at ? at : (DateTime?)null;
        var run = stop is { TakesWholeView: true } ? MachineRunState.Planned
            : stop is { IsNoData: true, IsUnqualified: true } || stop == null && state is not { Connected: true } ? MachineRunState.NoData
            : stop != null ? MachineRunState.Stopped
            : state!.Running ? MachineRunState.Running
            : state.BreakUntil != null ? MachineRunState.Planned
            : MachineRunState.Stopped;
        return new MachineStatus(run, stop, last) { BreakUntil = run == MachineRunState.Planned && stop == null ? state?.BreakUntil : null };
    }

    // End of the planned break the machine stands still in.
    public DateTime? BreakUntil { get; init; }

    public string Label => LabelOf(State);

    public static string LabelOf(MachineRunState state) => state switch
    {
        MachineRunState.Running => "En marche",
        MachineRunState.Stopped => "À l'arrêt",
        MachineRunState.Planned => "Arrêt planifié",
        _ => "Sans données",
    };

    // Class of the dot and of the chip (spiga.css).
    public string Css => State switch
    {
        MachineRunState.Running => "ok",
        MachineRunState.Stopped => "bad",
        MachineRunState.Planned => "warn",
        _ => "off",
    };

    // Why and since when: « Nettoyage planifié · depuis 1 h 15 »,
    // « cause à définir · depuis 12 min », « dernière donnée hier 22:10 ».
    public string? Detail(DateTime now) => State switch
    {
        MachineRunState.Running => null,
        MachineRunState.Planned when BreakUntil is { } end => $"pause · jusqu'à {end:HH:mm}",
        MachineRunState.NoData => LastData == null ? "aucune donnée récente" : "dernière donnée " + Fmt.Ago(LastData, now),
        _ => Stop is { } s ? $"{(s.IsUnqualified ? "cause à définir" : s.CauseText)} · depuis {Fmt.Since(s.Start, now)}" : null,
    };

    // « 8 en marche · 1 à l'arrêt · 1 arrêt planifié · 1 sans données »: every
    // machine is in one of them, so the count adds up.
    public static string Summary(IEnumerable<MachineStatus> machines)
    {
        var by = machines.GroupBy(m => m.State).ToDictionary(g => g.Key, g => g.Count());
        var parts = new List<string> { $"{by.GetValueOrDefault(MachineRunState.Running)} en marche" };
        if (by.TryGetValue(MachineRunState.Stopped, out var stopped))
            parts.Add($"{stopped} à l'arrêt");
        if (by.TryGetValue(MachineRunState.Planned, out var planned))
            parts.Add(Plural.Of(planned, "arrêt planifié", "arrêts planifiés"));
        if (by.TryGetValue(MachineRunState.NoData, out var silent))
            parts.Add($"{silent} sans données");
        return string.Join(" · ", parts);
    }
}

// How old the figures are. Production PCs write every few seconds: ten
// minutes without anything is worth saying, an hour means the figures stand
// still.
public enum DataFreshness { Fresh, Late, Stopped, None }

public static class DataAgeText
{
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan StoppedAfter = TimeSpan.FromHours(1);

    public static DataFreshness Of(DateTime? last, DateTime now)
        => last is not { Year: > 1 } at ? DataFreshness.None
            : now - at >= StoppedAfter ? DataFreshness.Stopped
            : now - at >= LateAfter ? DataFreshness.Late
            : DataFreshness.Fresh;

    public static string Text(DateTime? last, DateTime now) => Of(last, now) switch
    {
        DataFreshness.None => "Aucune donnée de production récente",
        DataFreshness.Stopped => $"Données arrêtées {(last!.Value.Date == now.Date ? "à" : $"au {last.Value:dd/MM} à")} {last.Value:HH:mm}",
        _ => $"Dernière donnée {(last!.Value.Date == now.Date ? "" : $"le {last.Value:dd/MM} ")}à {last.Value:HH:mm}",
    };
}
