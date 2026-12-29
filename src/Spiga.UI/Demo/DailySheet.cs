using Spiga.UI.Services;

namespace Spiga.UI.Demo;

// All that is known of one finished day.
public sealed record DailyDay(DateTime Date, IReadOnlyList<FabPoste> Postes, SiteDay Site, IReadOnlyList<EnergyDay> Energy)
{
    public FabKpi Kpi(string? atelier = null) => FabKpi.Of(Postes.Where(p => atelier == null || p.Line.Atelier == atelier));
}

// One line of the sheet. Of works on one day as on the whole month (sums
// first, then divides): the last column is never an average of percentages.
// Judge: the value and the number of days it covers; null = followed, no target.
public sealed record DailyRow(string Group, string Name, string Unit, string Target, int Decimals, PilotSource Source,
    Func<IReadOnlyList<DailyDay>, double?> Of, Func<double, int, PilotLevel>? Judge, bool Adds = false,
    Func<DailyDay, string>? Why = null, string? Link = null)
{
    public string Text(double? v) => v is { } x ? x.ToString("N" + Decimals, Fmt.French) : "";

    public string Said(double? v) => v == null ? Fmt.Missing : Unit.Length > 0 ? Text(v) + Fmt.Nbsp + Unit : Text(v);

    // Judged as it is written: 12,5 on the screen is not over a limit of 12,5.
    public PilotLevel? Level(double? v, int days = 1) => v is { } x && Judge != null ? Judge(Math.Round(x, Decimals), days) : null;
}

// The Daily as a spreadsheet: one line per indicator, one column per day, the
// month at the end (demonstration site only).
public static class DailySheet
{
    public const string Safety = "Sécurité", Output = "Production", Quality = "Qualité", Energy = "Énergie", Means = "Moyens";

    public static IReadOnlyList<DailyDay> Days(FabricationDemo fab, DateTime from, DateTime to)
        => Enumerable.Range(0, Math.Max(0, (to.Date - from.Date).Days + 1)).Select(i => from.Date.AddDays(i)).Select(day =>
        {
            var postes = fab.Postes(day, day);
            return new DailyDay(day, postes, fab.Day(day), EnergyDemo.Of(day, postes));
        }).ToList();

    public static IReadOnlyList<DailyRow> Rows(FabricationDemo fab)
    {
        var rows = new List<DailyRow>
        {
            Count(Safety, "Accidents", 0, d => d.Site.Accidents, PilotLevel.Rouge),
            Count(Safety, "Presqu'accidents", 0, d => d.Site.NearMisses, PilotLevel.Orange),
            new(Safety, "5S et hygiène", "%", "≥ 95", 0, PilotSource.Jour, Mean(d => d.Site.FiveS), (v, _) => Pilotage.Below(v, 95, 85)),
        };

        foreach (var atelier in Ateliers.All)
            rows.Add(Tonnes(atelier, fab.Lines.Where(l => l.Atelier == atelier).Sum(l => l.DayTargetT), atelier));
        var whole = fab.Lines.Sum(l => l.DayTargetT);
        rows.Add(Tonnes("Total fabriqué", whole, null));
        rows.Add(new(Output, "Réalisé / objectif", "%", "100", 0, PilotSource.Fiche, days => days.Count > 0 ? days.Sum(d => d.Kpi().Tonnes) / (whole * days.Count) * 100 : null,
            (v, _) => Pilotage.OfTarget(v), Why: d => ByAtelier(a => $"{Fmt.Num(d.Kpi(a).Tonnes / fab.Lines.Where(l => l.Atelier == a).Sum(l => l.DayTargetT) * 100)} %"), Link: "fabrication/lignes"));
        var trs = fab.Lines.Sum(l => l.TrsTarget * l.NominalTph) / fab.Lines.Sum(l => l.NominalTph);
        rows.Add(new(Output, "TRS fabrication", "%", "≥ " + Fmt.Num(trs), 1, PilotSource.Automatique, days => FabKpi.Of(days.SelectMany(d => d.Postes)).Trs,
            (v, _) => Pilotage.OfTrs(v), Why: d => Worst(d, k => k.Trs, low: true, "TRS"), Link: "fabrication/arrets"));

        foreach (var atelier in Ateliers.All)
        {
            var max = fab.Lines.First(l => l.Atelier == atelier).HumidityMax;
            rows.Add(new(Quality, "Humidité " + atelier.ToLower(Fmt.French), "%", "≤ " + Fmt.Num(max, 1), 1, PilotSource.Fiche,
                days => FabKpi.Of(days.SelectMany(d => d.Postes).Where(p => p.Line.Atelier == atelier)).Humidity, (v, _) => Humidity(v, max),
                Why: d => string.Join(" · ", d.Postes.Where(p => p.Line.Atelier == atelier).GroupBy(p => p.Line).Select(g => $"{Short(g.Key)} {Fmt.Pct(FabKpi.Of(g).Humidity)}")),
                Link: "pilotage/humidite"));
        }
        rows.Add(new(Quality, "Déchets", "%", "≤ 1,5", 2, PilotSource.Fiche, days => FabKpi.Of(days.SelectMany(d => d.Postes)).WastePercent,
            (v, _) => v > 2 ? PilotLevel.Rouge : v > 1.5 ? PilotLevel.Orange : PilotLevel.Vert, Why: d => Worst(d, k => k.WastePercent, low: false, "déchets"), Link: "fabrication/fiche"));
        rows.Add(new(Quality, "Lots bloqués", "t", "0", 1, PilotSource.Jour, days => days.Sum(d => d.Site.BlockedT), (v, _) => v > 0 ? PilotLevel.Rouge : PilotLevel.Vert, Adds: true));
        rows.Add(new(Quality, "Réclamations", "", "≤ 1 / jour", 0, PilotSource.Jour, days => days.Sum(d => d.Site.Complaints), (v, n) => v > n ? PilotLevel.Orange : PilotLevel.Vert, Adds: true));

        rows.Add(new(Energy, "Électricité", "kWh", "", 0, PilotSource.Jour, days => days.Sum(d => d.Energy.Sum(e => e.Kwh)), null, Adds: true,
            Why: d => string.Join(" · ", d.Energy.Select(e => $"{e.Area} {Fmt.Num(e.Kwh)} kWh")), Link: "pilotage/energie"));
        rows.Add(new(Energy, "Électricité par tonne", "kWh/t", "≤ " + Fmt.Num(EnergyDemo.KwhTarget), 0, PilotSource.Automatique, days => EnergyDemo.KwhPerT(days.SelectMany(d => d.Energy)),
            (v, _) => EnergyDemo.Judge(v, EnergyDemo.KwhTarget), Why: d => ByAtelier(a => $"{Fmt.Num(EnergyDemo.KwhPerT(d.Energy.Where(e => EnergyDemo.AtelierOf(e.Area) == a)))} kWh/t"), Link: "pilotage/energie"));
        rows.Add(new(Energy, "Vapeur", "t", "", 0, PilotSource.Jour, days => days.Sum(d => d.Energy.Sum(e => e.SteamT)), null, Adds: true,
            Why: d => ByAtelier(a => $"{Fmt.Num(d.Energy.Where(e => EnergyDemo.AtelierOf(e.Area) == a).Sum(e => e.SteamT))} t"), Link: "pilotage/energie"));
        rows.Add(new(Energy, "Vapeur par tonne", "t/t", "≤ " + Fmt.Num(EnergyDemo.SteamTarget, 3), 3, PilotSource.Automatique, days => EnergyDemo.SteamPerT(days.SelectMany(d => d.Energy)),
            (v, _) => EnergyDemo.Judge(v, EnergyDemo.SteamTarget), Why: d => ByAtelier(a => $"{Fmt.Num(EnergyDemo.SteamPerT(d.Energy.Where(e => EnergyDemo.AtelierOf(e.Area) == a)), 3)} t/t"), Link: "pilotage/energie"));

        rows.Add(new(Means, "Présence fabrication", "%", "≥ 95", 0, PilotSource.Automatique, days => days.Sum(d => d.Site.Planned) is > 0 and var n ? days.Sum(d => d.Site.Present) * 100.0 / n : null,
            (v, _) => Pilotage.Below(v, 95, 85), Why: d => $"{d.Site.Present} présents sur {d.Site.Planned} prévus"));
        rows.Add(new(Means, "Préventif réalisé", "%", "≥ 90", 0, PilotSource.Automatique, Mean(d => d.Site.Preventive), (v, _) => Pilotage.Below(v, 90, 70)));
        rows.Add(new(Means, "Stock de semoule", "jours", "≥ 5", 1, PilotSource.Jour, Mean(d => d.Site.SemolinaDays), (v, _) => Pilotage.Below(v, 5, 3)));
        rows.Add(new(Means, "Stock d'emballages", "jours", "≥ 5", 1, PilotSource.Jour, Mean(d => d.Site.PackagingDays), (v, _) => Pilotage.Below(v, 5, 3)));
        return rows;

        DailyRow Tonnes(string name, double target, string? atelier) => new(Output, name, "t", Fmt.Num(target), 0, PilotSource.Fiche, days => days.Sum(d => d.Kpi(atelier).Tonnes),
            (v, n) => Pilotage.OfTarget(v / (target * n) * 100), Adds: true,
            Why: d => atelier == null ? ByAtelier(a => $"{Fmt.Num(d.Kpi(a).Tonnes)} t")
                : string.Join(" · ", d.Postes.Where(p => p.Line.Atelier == atelier).GroupBy(p => p.Line).Select(g => $"{Short(g.Key)} {Fmt.Num(g.Sum(p => p.Tonnes))} t")),
            Link: "fabrication/lignes");
    }

    // Over the limit: orange, by more than 0,2 point: red.
    public static PilotLevel Humidity(double value, double max)
        => Math.Round(value, 1) <= max ? PilotLevel.Vert : Math.Round(value - max, 1) <= 0.2 ? PilotLevel.Orange : PilotLevel.Rouge;

    public static string Short(FabLine line) => FabText.Code(line);

    private static DailyRow Count(string group, string name, int allowed, Func<DailyDay, int> of, PilotLevel over)
        => new(group, name, "", allowed.ToString(), 0, PilotSource.Jour, days => days.Sum(of), (v, n) => v > allowed * n ? over : PilotLevel.Vert, Adds: true);

    private static Func<IReadOnlyList<DailyDay>, double?> Mean(Func<DailyDay, double> of) => days => days.Count > 0 ? days.Average(of) : null;

    private static string ByAtelier(Func<string, string> of) => string.Join(" · ", Ateliers.All.Select(a => a + " " + of(a)));

    private static string Worst(DailyDay d, Func<FabKpi, double?> of, bool low, string what)
    {
        var lines = d.Postes.GroupBy(p => p.Line).Select(g => (Line: g.Key, V: of(FabKpi.Of(g)))).Where(x => x.V != null);
        return (low ? lines.OrderBy(x => x.V) : lines.OrderByDescending(x => x.V)).Take(2).ToList() is { Count: > 0 } w
            ? "Le plus à surveiller : " + string.Join(", ", w.Select(x => $"{Short(x.Line)} ({what} {Fmt.Pct(x.V)})")) : "";
    }
}
