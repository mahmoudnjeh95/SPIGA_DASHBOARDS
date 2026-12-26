using System.Globalization;
using Spiga.Core.Staff;

namespace Spiga.Core.Waste;

// The rules of the waste entry, set in Règles and kept in the settings
// (SettingKeys.WasteRule): from which quantity an entry is asked once before
// it is saved (and flagged to the validator), and whether waste may be entered
// for a poste of today that has not started. The defaults are how the
// application has always worked.
public sealed class WasteRule
{
    public static readonly RuleField PackagingField = new("Déchet emballage, quantité à confirmer", 1, WasteFormCheck.MaxKg, "kg");
    public static readonly RuleField ProductField = new("Déchet produit, quantité à confirmer", 1, WasteFormCheck.MaxKg, "kg");

    public double PackagingLimitKg { get; set; } = 200;
    public double ProductLimitKg { get; set; } = 5_000;
    public bool AllowNotStarted { get; set; } = true;

    public double LimitKg(WasteKind kind) => kind == WasteKind.Emballage ? PackagingLimitKg : ProductLimitKg;

    public bool IsUnusual(WasteKind kind, double kg) => kg > LimitKg(kind);

    public string? Problem() => PackagingField.Check(PackagingLimitKg) ?? ProductField.Check(ProductLimitKg);

    public string Describe()
    {
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        return $"Confirmation au-delà de {PackagingLimitKg.ToString("0", fr)} kg (emballage) et {ProductLimitKg.ToString("0", fr)} kg (produit) ; "
               + $"poste pas encore commencé : saisie {(AllowNotStarted ? "acceptée" : "refusée")}";
    }
}
