using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Services;

// One machine of the operator's poste, as it is now.
public sealed record MachineLive(
    PlantMachine Machine, MachineState? State, OngoingStop? Stop, MachineFigures? Figures, double WasteKg, int WasteEntries)
{
    // What it makes now, or the last thing it made in the poste; null when
    // nothing is known (the card then says nothing).
    public string? Product { get; init; }

    public static string? ProductOf(string machineId, MachineState? state, IEnumerable<ProductionBucket> lots)
        => state?.Product is { Length: > 0 } now ? now
            : lots.Where(l => l.MachineId == machineId && !string.IsNullOrWhiteSpace(l.ProductName)).MaxBy(l => l.StartTime)?.ProductName;

    public bool Running => State is { Connected: true, Running: true } && Stop == null;
    public bool Connected => State?.Connected == true;
    public double? WasteShare => Figures is { } f ? WastePercent.Of(WasteKg, f.Kpi.ProductionKg) : null;
}

public sealed record PosteView(
    DateTime Date, int ShiftId, string Team, DateTime Start, DateTime End, DateTime LoadedAt,
    IReadOnlyList<MachineLive> Machines, string? ProductionError)
{
    // The team of the account works neither this poste nor one of the two
    // before: Date and ShiftId are the poste in progress, worked by Team.
    // Nothing of it is shown as the operator's; Next is his team's next poste.
    public bool OffDuty { get; init; }
    public (DateTime Date, int ShiftId)? Next { get; init; }

    // Share of the poste already worked, 0..1.
    public double Elapsed => Math.Clamp((LoadedAt - Start).TotalMinutes / (End - Start).TotalMinutes, 0, 1);
}

// The operator's home: his team's current poste (or the one just ended), and
// each machine he enters waste for, live from the production database, with
// the packaging waste entered on it during the poste.
public sealed class PosteBoard(PlantData plant, WasteService waste, TimeProvider clock, ISettingsStore settings)
{
    // The machines the account chose to see (« Mes machines »); empty = all.
    public async Task<IReadOnlyList<string>> OwnMachinesAsync(Actor actor)
        => await settings.GetAsync<List<string>>(SettingKeys.UserPosteMachines(actor.User.Id)) ?? new List<string>();

    public Task SetOwnMachinesAsync(Actor actor, IReadOnlyList<string> machineIds)
        => settings.SetAsync(SettingKeys.UserPosteMachines(actor.User.Id), machineIds.ToList(), actor.Login);

    public async Task<PosteView> LoadAsync(Actor actor)
    {
        var now = clock.GetLocalNow().DateTime;
        var poste = waste.CurrentPoste(actor);
        var (date, shift) = poste ?? (Shifts.ProductionDate(now), Shifts.At(now));
        var start = Shifts.Start(date, shift);
        var end = start.AddHours(8);
        if (poste == null)
            return new PosteView(date, shift, plant.TeamOnShift(date, shift), start, end, now, Array.Empty<MachineLive>(), null)
            {
                OffDuty = true,
                Next = NextPoste(date, shift, (d, s) => actor.IsOwnTeam(plant.TeamOnShift(d, s))),
            };
        var machines = await waste.MachinesFor(actor);
        var entries = (await waste.ListAsync(actor, WasteKind.Emballage, date, shift)).Where(e => e.Counts).ToList();

        var rows = new List<MachineLive>();
        string? error = null;
        try
        {
            var lots = await plant.LotsAsync(actor, Perm.DechetsSaisir, machines, start, end, shift);
            var stops = now < end ? await plant.OngoingStopsAsync() : new Dictionary<string, OngoingStop>();
            foreach (var m in machines)
            {
                var state = now < end ? await plant.StateAsync(m.Id) : null;
                rows.Add(new MachineLive(m, state, stops.GetValueOrDefault(m.Id), plant.Figures(m, lots),
                    entries.Where(e => e.MachineId == m.Id).Sum(e => e.QuantityKg), entries.Count(e => e.MachineId == m.Id))
                    { Product = MachineLive.ProductOf(m.Id, state, lots) });
            }
        }
        catch (Exception ex) when (ex is not AccessDeniedException)
        {
            SpigaDashboards.App.Services.AppLogger.Log("Mon poste, base de production illisible : " + ex.Message);
            error = "Base de production injoignable : état des machines indisponible.";
            rows = machines.Select(m => new MachineLive(m, null, null, null,
                entries.Where(e => e.MachineId == m.Id).Sum(e => e.QuantityKg), entries.Count(e => e.MachineId == m.Id))).ToList();
        }
        return new PosteView(date, shift, plant.TeamOnShift(date, shift), start, end, now, rows, error);
    }

    // The first poste after this one that `own` accepts, two weeks ahead at
    // most (the rotation is shorter); null: none planned.
    public static (DateTime Date, int ShiftId)? NextPoste(DateTime date, int shiftId, Func<DateTime, int, bool> own)
    {
        for (var d = date; d <= date.AddDays(14); d = d.AddDays(1))
            foreach (var s in Shifts.All)
                if ((d > date || s > shiftId) && own(d, s))
                    return (d, s);
        return null;
    }
}
