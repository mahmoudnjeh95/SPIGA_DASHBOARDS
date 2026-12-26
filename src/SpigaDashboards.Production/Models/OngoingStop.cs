using System.Globalization;

namespace SpigaDashboards.App.Models;

public enum OngoingStopKind
{
    // Nobody gave it a cause yet: "cause à définir", pop-up on the TV.
    Unqualified,
    // Qualified with a cause of the Panne family.
    Panne,
    // Qualified "Planifié", or inside an arrêt planifié slot of the calendar.
    Planned,
    // Inside a maintenance slot of the calendar.
    Maintenance,
    // Qualified with another cause (manque produit, absence opérateur...).
    Other,
}

// A line standing still right now (OngoingStopService), from the start of the
// stop, however long ago, with what the Planification window says about it.
public sealed class OngoingStop
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public string MachineId { get; init; } = "";
    public string MachineName { get; init; } = "";
    public string Sector { get; init; } = "";
    public DateTime Start { get; init; }
    // StatsViewer has no snapshot of the line right now (switched off...), and
    // had none for most of this stop (OngoingStopService.SilentSince).
    public bool IsNoData { get; init; }
    // Its last snapshot, when IsNoData: the line may have stood still a
    // little before going quiet.
    public DateTime? SilentSince { get; init; }
    public StopQualification? Qualification { get; init; }
    public MaintenanceEvent? Slot { get; init; }

    public OngoingStopKind Kind => Slot != null
        ? Slot.IsStop ? OngoingStopKind.Planned : OngoingStopKind.Maintenance
        : Qualification?.Cause?.Family switch
        {
            null => OngoingStopKind.Unqualified,
            CauseFamily.Panne => OngoingStopKind.Panne,
            CauseFamily.Planifie => OngoingStopKind.Planned,
            _ => OngoingStopKind.Other,
        };

    public bool IsUnqualified => Kind == OngoingStopKind.Unqualified;

    // Nothing received and nothing known (no slot, no cause): « Sans données »
    // on every screen, never a stop to explain. A planned stop or a panne
    // keeps its own words, even with the machine switched off.
    public bool IsSilent => IsUnqualified && IsNoData;
    // A real stop nobody explained: "cause à définir", pop-up.
    public bool NeedsCause => IsUnqualified && !IsNoData;

    // A maintenance: a maintenance slot of the calendar, or a stop qualified
    // "Maintenance préventive".
    public bool IsMaintenance => Kind == OngoingStopKind.Maintenance
        || Slot == null && Qualification?.CauseCode == "PREV";

    // Planned stop / maintenance (calendar or "Planifié"): the poste slide
    // gives the whole view to it until the line runs again. Any other stop
    // keeps the figures on screen, with the scrolling bar (StopTicker).
    public bool TakesWholeView => Kind is OngoingStopKind.Planned or OngoingStopKind.Maintenance;

    public string Title => IsSilent ? "SANS DONNÉES" : Kind switch
    {
        OngoingStopKind.Panne => "EN PANNE",
        OngoingStopKind.Planned => "ARRÊT PLANIFIÉ",
        OngoingStopKind.Maintenance => "MAINTENANCE",
        _ => "EN ARRÊT",
    };

    private DateTime Since => IsSilent && SilentSince is { } last ? last : Start;

    public string SinceText => Since.Date == DateTime.Today
        ? $"depuis {Since:HH:mm}"
        : string.Create(French, $"depuis le {Since:dd/MM} à {Since:HH:mm}");

    public string DurationText => FormatDuration(DateTime.Now - Since);

    // "Panne mécanique · Mâchoires de soudure · Karim", the calendar slot's
    // reason, or "Cause à définir".
    public string CauseText
    {
        get
        {
            if (Slot != null)
                return string.IsNullOrWhiteSpace(Slot.Task) ? (Slot.IsStop ? "Arrêt planifié" : "Maintenance") : Slot.Task.Trim();
            if (Qualification == null)
                return IsNoData ? "Aucun relevé de la machine" : "Cause à définir";
            return string.Join(" · ", new[] { StopCauses.Label(Qualification.CauseCode), Qualification.Component, Qualification.Technician, Qualification.Comment }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        }
    }

    // The cause alone ("Panne mécanique"), for the run-state slide: readable
    // from afar under ten photos, without component / technician / comment.
    public string ShortCause => Slot != null
        ? string.IsNullOrWhiteSpace(Slot.Task) ? (Slot.IsStop ? "Arrêt planifié" : "Maintenance") : Slot.Task.Trim()
        : Qualification == null ? "" : StopCauses.Label(Qualification.CauseCode);

    // "retour 15:30", "retour 12/11 08:00", "retour dépassé"; empty when not given.
    public string ShortReturnText => ExpectedEnd is not { } end ? ""
        : IsOverdue ? "retour dépassé"
        : end.Date == DateTime.Today ? $"retour {end:HH:mm}" : $"retour {end:dd/MM HH:mm}";

    // Planned end of the calendar slot, else the one given when qualifying
    // the stop (Pannes); flagged once passed with the line still stopped.
    public DateTime? ExpectedEnd => Slot?.PlannedEnd ?? Qualification?.ExpectedEnd;
    public bool IsOverdue => ExpectedEnd is { } end && end < DateTime.Now;

    public string ExpectedEndText => ExpectedEnd is { } end
        ? string.Create(French, $"Retour prévu le {end:dd/MM} à {end:HH:mm}") + (IsOverdue ? " — dépassé" : "")
        : "Retour prévu : non renseigné";

    // One line for the slide header and the pop-up.
    public string BannerText => $"{Title} {SinceText} ({DurationText})  ·  {CauseText}";

    // Scrolling bar (StopTicker): Title stays fixed on its left, this scrolls.
    public string TickerText => IsSilent ? $"{CauseText} {SinceText} ({DurationText})"
        : $"Ligne à l'arrêt {SinceText} ({DurationText})  ·  {CauseText}"
        + (ExpectedEnd != null ? "  ·  " + ExpectedEndText : "");

    // Colours of the bar, from Parametres > Couleurs (StopTickerSettings);
    // grey without data, which is no fault of the line.
    public string TickerColor => IsSilent ? "#64748B" : StopTickerSettings.Current.ColorFor(Kind);
    public string TickerTextColor => StopTickerSettings.Current.TextColor;
    public double TickerSpeed => StopTickerSettings.Current.SpeedPixelsPerSecond;

    // "12 min", "5 h 07", "3 j 04 h"
    public static string FormatDuration(TimeSpan span)
    {
        var minutes = (int)Math.Max(0, Math.Round(span.TotalMinutes));
        if (minutes < 60)
            return $"{minutes} min";
        if (minutes < 24 * 60)
            return $"{minutes / 60} h {minutes % 60:00}";
        return $"{minutes / (24 * 60)} j {minutes % (24 * 60) / 60:00} h";
    }
}

// A line that was stopped at the previous read of OngoingStopService and
// produces again: its slides show a green "REPRISE" bar for a few minutes
// (RecoveryBar), where the stop bar was.
public sealed record StopRecovery(OngoingStop Stop, DateTime At)
{
    public string Text => $"La ligne produit à nouveau  ·  arrêt de {OngoingStop.FormatDuration(At - Stop.Start)}  ·  {Stop.CauseText}";
}
