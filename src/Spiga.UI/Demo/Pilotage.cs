using Spiga.Core.Plant;

namespace Spiga.UI.Demo;

// What the preview screens of « Pilotage » work out from the simulated lines
// (demonstration site only).
public enum PilotLevel { Vert, Orange, Rouge }

// Where a figure comes from once the next phase is in place.
public enum PilotSource { Automatique, Fiche, Sage, Jour }

// One thing to discuss: what, how much, from where.
public sealed record PilotPoint(PilotLevel Level, string Title, string Detail, PilotSource Source);

public sealed record PilotLight(string Name, string Icon, IReadOnlyList<PilotPoint> Points)
{
    public PilotLevel Level => Points.Count == 0 ? PilotLevel.Vert : Points.Max(p => p.Level);
    public IEnumerable<PilotPoint> Open => Points.Where(p => p.Level != PilotLevel.Vert).OrderByDescending(p => p.Level);
}

public static class Pilotage
{
    // Stylesheet of these screens, a new address for each build.
    public static readonly string Css = "_content/Spiga.UI/spiga-demo-pilotage.css?v=" + typeof(Pilotage).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];

    public static string Class(PilotLevel level) => level switch { PilotLevel.Rouge => "bad", PilotLevel.Orange => "warn", _ => "ok" };

    public static string Word(PilotLevel level) => level switch { PilotLevel.Rouge => "Rouge", PilotLevel.Orange => "Orange", _ => "Vert" };

    // Under `bad`: red, under `good`: orange (production, staff, cover...).
    public static PilotLevel Below(double value, double good, double bad)
        => value < bad ? PilotLevel.Rouge : value < good ? PilotLevel.Orange : PilotLevel.Vert;

    // Tonnage against its target: green, orange, red.
    public static PilotLevel OfTarget(double percent) => Below(Math.Round(percent), 100, 90);

    public static PilotLevel OfTrs(double? trs, double target) => trs is { } t ? Below(t, target, target * 0.93) : PilotLevel.Vert;

    // The cause that stopped the line longest, over the three postes.
    public static (string Cause, double Minutes, int Count)? MainCause(IEnumerable<FabStop> stops, DateTime now)
        => stops.GroupBy(s => s.Cause).Select(g => ((string, double, int)?)(g.Key, g.Sum(s => s.MinutesAt(now)), g.Count()))
            .OrderByDescending(g => g!.Value.Item2).FirstOrDefault();

    public static string StatusClass(string status) => status switch
    {
        "HORS DE PORTÉE" => "bad",
        "ACCÉLÉRER" => "bad",
        "TENDU" => "warn",
        _ => "ok",
    };

    public static (string Text, string Css) Of(ExportState state) => state switch
    {
        ExportState.Soldee => ("Soldée", "ok"),
        ExportState.EnRetard => ("En retard", "bad"),
        ExportState.ARisque => ("À risque", "warn"),
        ExportState.Bloquee => ("Bloquée", ""),
        _ => ("Planifiée", "acc"),
    };

    // ---------- month ----------

    // Production days still to run in the month, the one going on counted for
    // what is left of it.
    public static double DaysLeft(FabricationDemo fab)
    {
        var next = new DateTime(fab.Today.Year, fab.Today.Month, 1).AddMonths(1);
        return Math.Max(0.05, (Shifts.Start(next, 1) - fab.Now).TotalDays);
    }

    // The three families together: the fabrication, not the whole plant.
    public const string Whole = "Fabrication";

    // The forecasts with the rest of the day going on counted (they leave it
    // out, which asks too much of the last days of the month), then their total.
    public static IReadOnlyList<MonthForecast> Month(FabricationDemo fab)
    {
        var left = DaysLeft(fab);
        var month = new DateTime(fab.Today.Year, fab.Today.Month, 1);
        var elapsed = Math.Max(0.3, (fab.Now - Shifts.Start(month, 1)).TotalDays);
        var list = fab.Forecasts().Select(f =>
        {
            var pace = f.DoneT / elapsed;
            var (low, high) = (Math.Min(f.RecentTpd, pace), Math.Max(f.RecentTpd, pace) * 1.03);
            return f with
            {
                RequiredTpd = f.RemainingT / left,
                LowT = f.DoneT + low * left, CentralT = f.DoneT + (low + high) / 2 * left, HighT = f.DoneT + high * left,
            };
        }).ToList();
        list.Add(new MonthForecast(Whole, list.Sum(f => f.TargetT), list.Sum(f => f.DoneT), list.Sum(f => f.RemainingT), list[0].DaysLeft,
            list.Sum(f => f.RequiredTpd), list.Sum(f => f.RecentTpd), list.Sum(f => f.LowT), list.Sum(f => f.CentralT), list.Sum(f => f.HighT)));
        return list;
    }
}
