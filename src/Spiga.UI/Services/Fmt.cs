using System.Globalization;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Services;

// French number formats of the screens ("78,4 %", "1 240 kg"): the only
// place where a figure gets its unit. The space before the unit does not
// break: a unit never goes alone to the next line.
public static class Fmt
{
    public const string Nbsp = "\u00A0";

    public static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public const string Missing = "N/D";

    public static string Pct(double? value, int decimals = 1)
        => value is { } v ? v.ToString("N" + decimals, French) + Nbsp + "%" : Missing;

    // The three factors of the TRS on one line: « D 95 % · P 91 % · Q 100 % »,
    // each letter kept with its figure.
    public static string Factors(double? availability, double? performance, double? quality)
        => $"D{Nbsp}{Pct(availability, 0)} · P{Nbsp}{Pct(performance, 0)} · Q{Nbsp}{Pct(quality, 0)}";

    // « cible 45 % » after a TRS; nothing without a target.
    public static string? TargetHint(double? target) => target == null ? null : "cible " + TargetPct(target);
    // A target as it was entered: "45 %", "62,5 %".
    public static string TargetPct(double? value)
        => value is { } v ? v.ToString("0.#", French) + Nbsp + "%" : Missing;

    // The share of waste, often far under 1 %: "1,25 %", "0,015 %" (never
    // "0,02 %" on one screen and "0,015 %" on the next).
    public static string SharePct(double? value)
        => value is { } v ? v.ToString(Math.Abs(v) is > 0 and < 0.1 ? "N3" : "N2", French) + Nbsp + "%" : Missing;

    public static string SignedPct(double? value, int decimals = 2)
        => value is { } v ? (v > 0 ? "+" : "") + v.ToString("N" + decimals, French) + Nbsp + "%" : Missing;

    // A weight ("1 003,4 g"), never signed.
    public static string Grams(double? value)
        => value is { } v ? v.ToString("N1", French) + Nbsp + "g" : Missing;

    // A deviation from a weight ("+3,4 g").
    public static string SignedGrams(double? value)
        => value is { } v ? (v > 0 ? "+" : "") + v.ToString("N1", French) + Nbsp + "g" : Missing;

    public static string Num(double? value, int decimals = 0)
        => value is { } v ? v.ToString("N" + decimals, French) : Missing;

    public static string Kg(double kg) => kg.ToString(kg >= 100 ? "N0" : "0.#", French) + Nbsp + "kg";

    // A weight as it was entered, to the gram: "0,125 kg", "12,5 kg".
    public static string KgExact(double kg) => kg.ToString("#,0.###", French) + Nbsp + "kg";

    // Totals: kg up to 10 tonnes, then tonnes, as the slides, the exports and
    // the WPF dashboard write them (one rule: KpiCalculator.FormatMass).
    public static string Mass(double kg) => SpigaDashboards.App.Services.KpiCalculator.FormatMass(kg).Replace(" ", Nbsp);

    // Masses read side by side (the tiles of a row, the parts of a total):
    // all in the unit of the largest, never "20 865 kg" beside "41,1 t".
    public static string MassAs(double kg, double largestKg)
        => largestKg < 10_000 ? Kg(kg) : (kg / 1000).ToString(kg is > 0 and < 100 ? "N3" : "N1", French) + Nbsp + "t";

    // Weight given away (positive) or missing (negative), in words: same
    // wording as the dashboard.
    public static string Giveaway(double kg) => kg < 0 ? "sous-poids " + Mass(-kg) : "surpoids " + Mass(kg);

    public static string Css(KpiSeverity severity) => severity switch
    {
        KpiSeverity.Good => "ok",
        KpiSeverity.Warning => "warn",
        KpiSeverity.Bad => "bad",
        _ => "nd",
    };

    // A date never read (default) is no date: "—", not "01/01/0001".
    public static string Date(DateTime? value) => value is { Year: > 1 } v ? v.ToString("dd/MM/yyyy HH:mm", French) : "—";

    // Length of a stop still going on: "12 min", "1 h 05", "2 j 3 h".
    public static string Since(DateTime start, DateTime now)
    {
        var d = now - start;
        if (d < TimeSpan.FromMinutes(1))
            return "moins d'une minute";
        if (d < TimeSpan.FromHours(1))
            return $"{(int)d.TotalMinutes} min";
        if (d < TimeSpan.FromDays(1))
            return $"{(int)d.TotalHours} h {d.Minutes:00}";
        return $"{(int)d.TotalDays} j {d.Hours} h";
    }

    public static string Ago(DateTime? value, DateTime now)
    {
        if (value is not { Year: > 1 } v)
            return "jamais";
        var d = now - v;
        if (d < TimeSpan.FromMinutes(1))
            return "à l'instant";
        if (d < TimeSpan.FromHours(1))
            return $"il y a {(int)d.TotalMinutes} min";
        if (v.Date == now.Date)
            return "aujourd'hui " + v.ToString("HH:mm", French);
        if (v.Date == now.Date.AddDays(-1))
            return "hier " + v.ToString("HH:mm", French);
        return v.ToString("dd/MM/yyyy HH:mm", French);
    }
}
