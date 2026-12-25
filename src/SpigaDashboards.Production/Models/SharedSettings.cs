using System.Text.Json;

namespace SpigaDashboards.App.Models;

// The part of AppSettings every PC must agree on, because it changes the
// numbers (TRS, speeds, stops, teams) or what every screen shows (slide
// rotation): kept in the shared database (dbo.AppSharedSettings) so a change
// made on one PC reaches the others. The rest (DB connection, PDF path,
// theme, TV screen, hidden machines, refresh cadences) belongs to each
// screen and stays in its settings.json.
public class SharedSettings
{
    public List<NominalRateEntry> NominalRates { get; set; } = new();
    public Dictionary<string, double> MachineTrsTargets { get; set; } = new();
    // null = saved by a version before per-machine tolerances: kept as is.
    public Dictionary<string, double>? MachineTrsTolerances { get; set; }
    // null = saved by a version before per-machine weight limits: kept as is.
    public Dictionary<string, WeightBand>? MachineWeightBands { get; set; }
    public List<PlannedBreak> PlannedBreaks { get; set; } = new();
    public int StopThresholdMinutes { get; set; }
    public TeamRotationSettings TeamRotation { get; set; } = new();
    public DateTime DataStartDate { get; set; }
    // Slide rotation (Parametres > Affichage). null = saved by a version
    // before 1.5.13, which didn't share it: each PC keeps its own.
    public List<SlideSetting>? Slides { get; set; }
    public int? SlideDurationSeconds { get; set; }
    // Colour limits (Parametres > Couleurs). null = saved by a version
    // before they could be set: each PC keeps its own.
    public ColorThresholds? Colors { get; set; }
    // Scrolling stop bar. null = saved by a version before it existed: each
    // PC keeps its own.
    public StopTickerSettings? StopTicker { get; set; }
    // Web dashboard: its lines and its rotation. null = saved by a version
    // before they existed: kept as they are.
    public List<DashboardLine>? DashboardLines { get; set; }
    public List<SlideSetting>? WebSlides { get; set; }
    // Stop alert of the web dashboard and TV: window, band or hidden. null =
    // saved by a version before the choice, which only knew on or off
    // (ShowWebStopAlerts, still written for those versions; null there too =
    // older still): kept as it is.
    public StopAlertDisplay? WebStopAlert { get; set; }
    public bool? ShowWebStopAlerts { get; set; }

    // The two together; now = the display in use.
    public StopAlertDisplay WebStopAlertOver(StopAlertDisplay now) => WebStopAlert ?? ShowWebStopAlerts switch
    {
        false => StopAlertDisplay.Hidden,
        true when now == StopAlertDisplay.Hidden => StopAlertDisplay.Window,
        _ => now,
    };

    public void SetWebStopAlert(StopAlertDisplay display)
        => (WebStopAlert, ShowWebStopAlerts) = (display, display != StopAlertDisplay.Hidden);

    public static SharedSettings From(AppSettings settings) => new()
    {
        NominalRates = settings.NominalRates,
        MachineTrsTargets = settings.MachineTrsTargets,
        MachineTrsTolerances = settings.MachineTrsTolerances,
        MachineWeightBands = settings.MachineWeightBands,
        PlannedBreaks = settings.PlannedBreaks,
        StopThresholdMinutes = settings.StopThresholdMinutes,
        TeamRotation = settings.TeamRotation,
        DataStartDate = settings.DataStartDate,
        Slides = settings.Slides,
        SlideDurationSeconds = settings.SlideDurationSeconds,
        Colors = settings.Colors,
        StopTicker = settings.StopTicker,
        DashboardLines = settings.DashboardLines,
        WebSlides = settings.WebSlides,
        WebStopAlert = settings.WebStopAlert,
        ShowWebStopAlerts = settings.ShowWebStopAlerts,
    };

    public void ApplyTo(AppSettings settings)
    {
        settings.NominalRates = NominalRates;
        settings.MachineTrsTargets = MachineTrsTargets;
        if (MachineTrsTolerances != null)
            settings.MachineTrsTolerances = MachineTrsTolerances;
        if (MachineWeightBands != null)
            settings.MachineWeightBands = MachineWeightBands;
        settings.PlannedBreaks = PlannedBreaks;
        settings.StopThresholdMinutes = StopThresholdMinutes;
        // null = saved by a PC that does not know the earlier rotations: they
        // are not forgotten.
        TeamRotation.Earlier ??= settings.TeamRotation.Earlier;
        settings.TeamRotation = TeamRotation;
        settings.DataStartDate = DataStartDate;
        if (Slides != null)
            settings.Slides = Slides;
        if (SlideDurationSeconds is int seconds)
            settings.SlideDurationSeconds = seconds;
        if (Colors != null)
            settings.Colors = Colors;
        if (StopTicker != null)
            settings.StopTicker = StopTicker;
        if (DashboardLines != null)
            settings.DashboardLines = DashboardLines;
        if (WebSlides != null)
            settings.WebSlides = WebSlides;
        settings.WebStopAlert = WebStopAlertOver(settings.WebStopAlert);
        DashboardLine.Upgrade(settings.DashboardLines, settings.WebSlides);
    }

    // What an older version did not save, taken from the settings in use, as
    // ApplyTo leaves it.
    public SharedSettings CompletedWith(AppSettings settings)
    {
        MachineTrsTolerances ??= settings.MachineTrsTolerances;
        MachineWeightBands ??= settings.MachineWeightBands;
        Slides ??= settings.Slides;
        SlideDurationSeconds ??= settings.SlideDurationSeconds;
        Colors ??= settings.Colors;
        StopTicker ??= settings.StopTicker;
        DashboardLines ??= settings.DashboardLines;
        WebSlides ??= settings.WebSlides;
        SetWebStopAlert(WebStopAlertOver(settings.WebStopAlert));
        TeamRotation.Earlier ??= settings.TeamRotation.Earlier;
        return Clone();
    }

    // A copy of its own: changing it changes nothing in use.
    public SharedSettings Clone() => Deserialize(ToJson())!;

    public string ToJson() => JsonSerializer.Serialize(this);

    public static string Serialize(AppSettings settings) => From(settings).ToJson();

    public static SharedSettings? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SharedSettings>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
