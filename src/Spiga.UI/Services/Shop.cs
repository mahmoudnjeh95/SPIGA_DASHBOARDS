using Spiga.Core.Security;

namespace Spiga.UI.Services;

// The atelier a screen of the demonstration is about: its word, its icon and
// its colour (data-shop, spiga.css) are the same everywhere. "" = neither
// (administration, account).
public static class Shop
{
    public const string Fab = "fab", Cond = "cond", Usine = "usine";

    public static string Key(string? menuGroup) => menuGroup switch
    {
        ModuleCatalog.FabricationGroup => Fab,
        ModuleCatalog.UsineGroup => Usine,
        { } g when g.StartsWith(ModuleCatalog.ConditionnementGroup, StringComparison.Ordinal) => Cond,
        _ => "",
    };

    public static string Icon(string shop) => shop switch { Fab => "epi", Cond => "conditionnement", _ => "ateliers" };

    public static string Name(string shop) => shop switch { Fab => "Fabrication", Cond => "Conditionnement", _ => "Usine" };

    // Said beside the name, for who does not know the word.
    public static string Says(string shop) => shop switch
    {
        Fab => "semoule → semi-fini · presses, rouleurs, séchoirs · Brigades 1 à 4",
        Cond => "semi-fini → produit fini · peseuses, ensacheuses · Équipes A à D",
        _ => "les deux ateliers côte à côte, chacun avec ses équipes",
    };
}
