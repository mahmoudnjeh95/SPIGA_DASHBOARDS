using Spiga.Core.Plant;
using Spiga.Core.Security;

namespace Spiga.UI.Demo;

// Electricity and steam of one area over one production day.
public sealed record EnergyDay(DateTime Date, string Area, double Tonnes, double Kwh, double SteamT);

// Simulated meters (demonstration site only), worked out from the postes: part
// of the consumption follows the tonnage, the rest runs as long as the line is
// open. A line that stops therefore costs more per tonne, as in a real plant.
public static class EnergyDemo
{
    public const string Packing = "Conditionnement", Utilities = "Utilités : air, froid, éclairage";
    // The lines of the plant (FabGroup), then what makes no tonne of its own.
    public static readonly IReadOnlyList<string> Areas = new[] { "CC1", "CC2", "CC3", "CC4", "PC", "PL", Packing, Utilities };

    public static string? AtelierOf(string area) => area[..2] switch { "CC" => Ateliers.Couscous, "PC" => Ateliers.Courtes, "PL" => Ateliers.Longues, _ => null };
    public static string Name(string area) => AtelierOf(area) == null ? area : "Ligne " + area;
    private static string AreaOf(FabLine line) => line.Atelier == Ateliers.Couscous ? line.Id[1..] : line.Id[1..3];

    // Objectives of the whole plant, per tonne made.
    public const double KwhTarget = 112, SteamTarget = 0.405;

    private sealed record Need(double KwhPerT, double KwhPerHour, double SteamPerT, double SteamPerHour, double KwhTarget, double SteamTarget);

    private static readonly Dictionary<string, Need> Needs = new()
    {
        [Ateliers.Couscous] = new(52, 76, 0.38, 0.165, 79, 0.44),
        [Ateliers.Courtes] = new(70, 37, 0.26, 0.08, 92, 0.31),
        [Ateliers.Longues] = new(80, 27, 0.30, 0.06, 106, 0.36),
    };

    // Per tonne; null for the rest of the plant, which makes no tonne of its own.
    public static double? KwhTargetOf(string area) => AtelierOf(area) is { } a && Needs.TryGetValue(a, out var n) ? n.KwhTarget : null;
    public static double? SteamTargetOf(string area) => AtelierOf(area) is { } a && Needs.TryGetValue(a, out var n) ? n.SteamTarget : null;

    public static IReadOnlyList<EnergyDay> Of(DateTime day, IReadOnlyCollection<FabPoste> postes)
    {
        var list = Areas.Where(a => AtelierOf(a) != null).Select(area =>
        {
            var atelier = AtelierOf(area)!;
            var (need, own) = (Needs[atelier], postes.Where(p => AreaOf(p.Line) == area).ToList());
            var (tonnes, hours) = (own.Sum(p => p.Tonnes), own.Sum(p => p.OpenMinutes) / 60);
            return new EnergyDay(day.Date, area, tonnes, Math.Round((tonnes * need.KwhPerT + hours * need.KwhPerHour) * Drift(atelier + "E", day, 0.035)),
                Math.Round((tonnes * need.SteamPerT + hours * need.SteamPerHour) * Drift(atelier + "V", day, 0.04), 1));
        }).ToList();
        var elapsed = postes.Count == 0 ? 0 : postes.GroupBy(p => p.Line.Id).Max(g => g.Sum(p => p.OpenMinutes)) / 1440;
        var made = list.Sum(e => e.Tonnes);
        list.Add(new EnergyDay(day.Date, Packing, 0, Math.Round((700 * elapsed + 6 * made) * Drift("K", day, 0.03)), 0));
        list.Add(new EnergyDay(day.Date, Utilities, 0, Math.Round((3500 * elapsed + 8 * made) * Drift("R", day, 0.03)), 0));
        return list;
    }

    // Two slow waves, the same on every PC: a few percent around 1.
    private static double Drift(string key, DateTime day, double size)
    {
        var (n, shift) = ((day.Date - new DateTime(2026, 1, 1)).Days, key.Sum(c => c));
        return 1 + size * (0.6 * Math.Sin(n / 2.9 + shift) + 0.4 * Math.Sin(n * 1.7 + shift * 3));
    }

    // Sums first, then divides. Null: nothing made.
    public static double? KwhPerT(IEnumerable<EnergyDay> days) => PerT(days, e => e.Kwh);
    public static double? SteamPerT(IEnumerable<EnergyDay> days) => PerT(days, e => e.SteamT);

    private static double? PerT(IEnumerable<EnergyDay> days, Func<EnergyDay, double> used)
    {
        var list = days.ToList();
        return list.Sum(e => e.Tonnes) is > 0 and var t ? list.Sum(used) / t : null;
    }

    // ---------- the cogeneration ----------

    // Of the gas burnt: 40 % becomes electricity, about as much heat for the dryers.
    public const double KwhPerNm3 = 10.3, YieldTarget = 75;
    // What a tonne of steam holds, and what the boiler makes of its gas.
    public const double KwhPerSteamT = 650, BoilerYield = 0.9;

    public static CogenDay Cogen(DateTime day, IReadOnlyCollection<EnergyDay> energy)
    {
        var used = energy.Sum(e => e.Kwh);
        var hours = Math.Round(22.4 + 6 * (Drift("H", day, 0.2) - 1), 1);
        var made = Math.Round(used * 0.9 * hours / 23.5 / 10) * 10;
        var sold = Math.Round(made * 0.02 * Drift("S", day, 0.3) / 10) * 10;
        var gas = Math.Round(made / (0.398 * Drift("G", day, 0.02)) / KwhPerNm3);
        return new CogenDay(day.Date, gas, made, Math.Round(gas * KwhPerNm3 * 0.41 * Drift("C", day, 0.03) / 10) * 10, used - made + sold, sold, hours);
    }

    // Up to the objective: green; up to 5 % over: orange.
    public static PilotLevel Judge(double value, double target)
        => value <= target ? PilotLevel.Vert : value <= target * 1.05 ? PilotLevel.Orange : PilotLevel.Rouge;
}

// The meters of the cogenerator over one day. By: who typed them, null = simulated.
public sealed record CogenDay(DateTime Date, double GasNm3, double MadeKwh, double HeatKwh, double BoughtKwh, double SoldKwh, double Hours, string? By = null)
{
    public double GasKwh => GasNm3 * EnergyDemo.KwhPerNm3;
    public double LostKwh => Math.Max(0, GasKwh - MadeKwh - HeatKwh);
    // What the plant used.
    public double UsedKwh => MadeKwh + BoughtKwh - SoldKwh;
    public double? Yield => GasKwh > 0 ? (MadeKwh + HeatKwh) / GasKwh * 100 : null;
    // The share of its electricity the plant makes itself.
    public double? Autonomy => UsedKwh > 0 ? Math.Min(100, (MadeKwh - SoldKwh) / UsedKwh * 100) : null;
    public double? PowerKw => Hours > 0 ? MadeKwh / Hours : null;
}

// Meters typed on the screen, kept in memory until the restart.
public sealed partial class FabricationDemo
{
    private readonly Dictionary<DateTime, CogenDay> _meters = new();

    public CogenDay Cogen(DateTime day, IReadOnlyCollection<EnergyDay> energy)
    {
        lock (_gate)
            return _meters.TryGetValue(day.Date, out var typed) ? typed : EnergyDemo.Cogen(day, energy);
    }

    public void SaveMeters(Actor actor, CogenDay typed)
    {
        Demand(actor, Perm.PilotageActions);
        actor.Demand(Perm.View(Modules.Energie));
        if (typed.Date.Date >= Today)
            throw new RuleViolationException("La saisie des compteurs est possible uniquement pour une journée terminée.");
        if (new[] { typed.GasNm3, typed.MadeKwh, typed.HeatKwh, typed.BoughtKwh, typed.SoldKwh, typed.Hours }.Any(v => v < 0) || typed.Hours > 24)
            throw new RuleViolationException("Vérifiez les valeurs : elles doivent être positives et la durée de marche ne peut pas dépasser 24 h.");
        if (typed.MadeKwh + typed.HeatKwh > typed.GasKwh)
            throw new RuleViolationException("L'électricité et la chaleur produites dépassent l'énergie du gaz consommé : vérifiez les relevés.");
        if (typed.SoldKwh > typed.MadeKwh)
            throw new RuleViolationException("L'électricité cédée ne peut pas dépasser l'électricité produite.");
        lock (_gate)
            _meters[typed.Date.Date] = typed with { Date = typed.Date.Date, By = actor.DisplayName };
    }
}
