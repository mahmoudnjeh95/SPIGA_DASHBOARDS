using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Services;

public sealed class MachineRow
{
    public required MachineFigures Figures { get; init; }
    public MachineState? State { get; set; }
    public double WasteKg { get; set; }
    public PlantMachine Machine => Figures.Machine;
}

public sealed class SectorRow
{
    public required string Sector { get; init; }
    public KpiSummary? Kpi { get; init; }
    public double? TrsTarget { get; init; }
    public double PackagingWasteKg { get; init; }
    public double ProductWasteKg { get; init; }
    // Number of entries: none = nothing entered, not "0 kg of waste".
    public int PackagingEntries { get; init; }
    public int ProductEntries { get; init; }
    public int Machines { get; init; }
}

public sealed class PlantSnapshot
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public bool IsLive { get; init; }
    public string? ProductionError { get; init; }
    public KpiSummary? Total { get; init; }
    public double? TrsTarget { get; init; }
    public List<MachineRow> Machines { get; init; } = new();
    public List<SectorRow> Sectors { get; init; } = new();
    // « Mes machines » of the account: how many are counted (null = every
    // machine it may see).
    public int? Selection { get; init; }
    public double PackagingWasteKg { get; init; }
    public double ProductWasteKg { get; init; }
    public int PackagingEntries { get; init; }
    public int ProductEntries { get; init; }
    // Not validated yet: still to validate, or sent back to be corrected.
    public (int ToValidate, int Returned) PackagingPending { get; init; }
    public (int ToValidate, int Returned) ProductPending { get; init; }
    public string PackagingOpen => Open(PackagingPending);
    public string ProductOpen => Open(ProductPending);

    // " · 7 à valider · 2 renvoyées", nothing when all is validated.
    private static string Open((int ToValidate, int Returned) p)
        => WasteStatuses.Open(p.ToValidate, p.Returned) is { } open ? " · " + open : "";

    public double? PackagingWastePercent
        => Total is { ProductionKg: > 0 } t ? PackagingWasteKg / (t.ProductionKg + PackagingWasteKg) * 100 : null;
}

// Assembles the figures of the dashboards from the production database
// (read only) and the waste entries, inside the actor's data scope.
public sealed class DashboardQueries(PlantData plant, WasteService waste, TimeProvider clock)
{
    // `permission`: the "voir" of the calling screen; its scope decides
    // which machines, sectors and postes are counted. only: the account's
    // « Mes machines » (empty or none of them visible = all): the figures,
    // sectors and waste of those machines alone.
    public async Task<PlantSnapshot> LoadAsync(Actor actor, string permission, DateTime from, DateTime to, string? sector, int? shiftId,
        IReadOnlyCollection<string>? only = null)
    {
        var now = clock.GetLocalNow().DateTime;
        var live = now >= from && now < to;

        var entries = (await waste.ForDashboardAsync(actor, from, to.AddDays(-1)))
            .Where(e => sector == null || e.Sector == sector)
            .Where(e => shiftId == null || e.ShiftId == shiftId)
            .ToList();

        List<MachineRow> rows = new();
        KpiSummary? total = null;
        string? error = null;
        IReadOnlyList<PlantMachine> machines = Array.Empty<PlantMachine>();
        List<ProductionBucket> lots = new();
        int? selection = null;
        try
        {
            machines = await plant.MachinesFor(actor, permission, sector);
            if (only is { Count: > 0 })
            {
                var chosen = only.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kept = machines.Where(m => chosen.Contains(m.Id)).ToList();
                if (kept.Count > 0 && kept.Count < machines.Count)
                {
                    machines = kept;
                    selection = kept.Count;
                    var ids = kept.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var keptSectors = kept.Select(m => m.Sector).ToHashSet();
                    // Waste of a machine: that machine's; of a sector: a sector with one of them.
                    entries = entries.Where(e => e.MachineId is { Length: > 0 } id ? ids.Contains(id) : keptSectors.Contains(e.Sector)).ToList();
                }
            }
            lots = await plant.LotsAsync(actor, permission, machines, from, to, shiftId);
            total = PlantData.Total(lots);
            foreach (var machine in machines)
            {
                var row = new MachineRow
                {
                    Figures = plant.Figures(machine, lots),
                    WasteKg = entries.Where(e => e.Kind == WasteKind.Emballage && e.MachineId == machine.Id).Sum(e => e.QuantityKg),
                };
                if (live)
                    row.State = await plant.StateAsync(machine.Id);
                rows.Add(row);
            }
        }
        catch (Exception ex) when (ex is not AccessDeniedException)
        {
            SpigaDashboards.App.Services.AppLogger.Log("Indicateurs, base de production illisible : " + ex.Message);
            error = "Base de production injoignable : les indicateurs de production ne sont pas calculés.";
        }

        var sectors = Core.Plant.Sectors.All
            .Where(s => (sector == null || s == sector) && actor.Allows(permission, s))
            // A sector without machine nor entry says nothing (kept when the
            // machines could not be read).
            .Where(s => machines.Any(m => m.Sector == s) || selection == null && (error != null || entries.Any(e => e.Sector == s)))
            .Select(s =>
            {
                var sectorMachines = machines.Where(m => m.Sector == s).ToList();
                var sectorLots = lots.Where(l => sectorMachines.Any(m => m.Id == l.MachineId)).ToList();
                return new SectorRow
                {
                    Sector = s,
                    Kpi = error == null && sectorMachines.Count > 0 ? PlantData.Total(sectorLots) : null,
                    TrsTarget = plant.AverageTrsTarget(sectorMachines),
                    Machines = sectorMachines.Count,
                    PackagingWasteKg = entries.Where(e => e.Kind == WasteKind.Emballage && e.Sector == s).Sum(e => e.QuantityKg),
                    ProductWasteKg = entries.Where(e => e.Kind == WasteKind.Produit && e.Sector == s).Sum(e => e.QuantityKg),
                    PackagingEntries = entries.Count(e => e.Kind == WasteKind.Emballage && e.Sector == s),
                    ProductEntries = entries.Count(e => e.Kind == WasteKind.Produit && e.Sector == s),
                };
            })
            .ToList();

        (int, int) Pending(WasteKind kind)
            => (entries.Count(e => e.Kind == kind && e.Status is not (WasteStatus.Validee or WasteStatus.Renvoyee)),
                entries.Count(e => e.Kind == kind && e.Status == WasteStatus.Renvoyee));

        return new PlantSnapshot
        {
            From = from,
            To = to,
            IsLive = live,
            ProductionError = error,
            Total = total,
            TrsTarget = plant.AverageTrsTarget(machines),
            Machines = rows,
            Sectors = sectors,
            Selection = selection,
            PackagingWasteKg = entries.Where(e => e.Kind == WasteKind.Emballage).Sum(e => e.QuantityKg),
            ProductWasteKg = entries.Where(e => e.Kind == WasteKind.Produit).Sum(e => e.QuantityKg),
            PackagingEntries = entries.Count(e => e.Kind == WasteKind.Emballage),
            ProductEntries = entries.Count(e => e.Kind == WasteKind.Produit),
            PackagingPending = Pending(WasteKind.Emballage),
            ProductPending = Pending(WasteKind.Produit),
        };
    }
}
