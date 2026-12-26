namespace SpigaDashboards.App.Models;

// How the web dashboard and the TV screens tell that a line is stopped with
// no cause yet (Paramètres > Affichage). Saved as a number: only add at the end.
public enum StopAlertDisplay
{
    // The red window over the slide, 20 s, again every 30 min.
    Window,
    // A thin line above the slide, which keeps all its content; there as long
    // as a stop has no cause.
    Band,
    Hidden,
}

public static class StopAlertDisplays
{
    public static readonly IReadOnlyList<StopAlertDisplay> All = Enum.GetValues<StopAlertDisplay>();

    public static string Label(StopAlertDisplay display) => display switch
    {
        StopAlertDisplay.Band => "Bandeau fin",
        StopAlertDisplay.Hidden => "Masquée",
        _ => "Fenêtre sur la diapositive",
    };
}
