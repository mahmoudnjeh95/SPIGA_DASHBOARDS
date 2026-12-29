using Spiga.Core.Plant;

namespace Spiga.UI.Demo;

// Electricity and steam of one area over one production day.
public sealed record EnergyDay(DateTime Date, string Area, double Tonnes, double Kwh, double SteamT);

// Simulated meters (demonstration site only), worked out from the postes: part
// of the consumption follows the tonnage, the rest runs as long as the line is
// open. A line that stops therefore costs more per tonne, as in a real plant.
public static class EnergyDemo
{
    public const string Rest = "Conditionnement et utilités";
    public static readonly IReadOnlyList<string> Areas = Ateliers.All.Append(Rest).ToList();

    // Objectives of the whole plant, per tonne made.
    public const double KwhTarget = 112, SteamTarget = 0.375;

    private sealed record Need(double KwhPerT, double KwhPerHour, double SteamPerT, double SteamPerHour, double KwhTarget, double SteamTarget);

    private static readonly Dictionary<string, Need> Needs = new()
    {
        [Ateliers.Couscous] = new(52, 55, 0.38, 0.12, 79, 0.44),
        [Ateliers.Courtes] = new(70, 60, 0.26, 0.13, 92, 0.31),
        [Ateliers.Longues] = new(80, 45, 0.30, 0.10, 106, 0.36),
    };

    // Per tonne; null for the rest of the plant, which makes no tonne of its own.
    public static double? KwhTargetOf(string area) => Needs.TryGetValue(area, out var n) ? n.KwhTarget : null;
    public static double? SteamTargetOf(string area) => Needs.TryGetValue(area, out var n) ? n.SteamTarget : null;

    public static IReadOnlyList<EnergyDay> Of(DateTime day, IReadOnlyCollection<FabPoste> postes)
    {
        var list = Ateliers.All.Select(atelier =>
        {
            var (need, own) = (Needs[atelier], postes.Where(p => p.Line.Atelier == atelier).ToList());
            var (tonnes, hours) = (own.Sum(p => p.Tonnes), own.Sum(p => p.OpenMinutes) / 60);
            return new EnergyDay(day.Date, atelier, tonnes, Math.Round((tonnes * need.KwhPerT + hours * need.KwhPerHour) * Drift(atelier + "E", day, 0.035)),
                Math.Round((tonnes * need.SteamPerT + hours * need.SteamPerHour) * Drift(atelier + "V", day, 0.04), 1));
        }).ToList();
        var elapsed = postes.Count == 0 ? 0 : postes.GroupBy(p => p.Line.Id).Max(g => g.Sum(p => p.OpenMinutes)) / 1440;
        list.Add(new EnergyDay(day.Date, Rest, 0, Math.Round((4200 * elapsed + 14 * list.Sum(e => e.Tonnes)) * Drift("R", day, 0.03)), 0));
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

    // Up to the objective: green; up to 5 % over: orange.
    public static PilotLevel Judge(double value, double target)
        => value <= target ? PilotLevel.Vert : value <= target * 1.05 ? PilotLevel.Orange : PilotLevel.Rouge;
}
