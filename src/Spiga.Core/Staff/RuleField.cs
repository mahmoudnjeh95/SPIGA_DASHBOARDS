using System.Globalization;

namespace Spiga.Core.Staff;

// A number of Administration › Règles: the name shown to the user, and what
// it accepts. The screen reads what was typed with it, the service checks
// what it is given with it: same limits, same words.
public sealed record RuleField(string Name, double Min, double Max, string Unit = "", bool Whole = true, bool Optional = false)
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    // Typed text to a number. An empty field is refused (never read as 0),
    // unless empty means something for this field.
    public (double? Value, string? Problem) Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0)
            return (null, Optional ? null : $"« {Name} » est vide : indiquez {Accepts}.");
        // A number field gives a dot, whatever the language.
        if (!double.TryParse(text.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v))
            return (null, $"« {Name} » : « {text} » n'est pas accepté, indiquez {Accepts}.");
        return (v, Check(v));
    }

    public string? Check(double? value)
        => value is not { } v ? (Optional ? null : $"« {Name} » est vide : indiquez {Accepts}.")
            : v >= Min && v <= Max && (!Whole || v == Math.Floor(v)) ? null
            : $"« {Name} » : {v.ToString("#,0.##", French)} n'est pas accepté, indiquez {Accepts}.";

    private string Accepts
        => $"un nombre{(Whole ? " entier" : "")} de {Min.ToString("#,0", French)} à {Max.ToString("#,0", French)}{(Unit.Length > 0 ? " " + Unit : "")}";
}
