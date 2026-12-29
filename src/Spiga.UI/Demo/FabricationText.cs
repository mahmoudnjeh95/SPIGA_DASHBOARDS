using SpigaDashboards.App.Models;
using Spiga.UI.Services;

namespace Spiga.UI.Demo;

// Wording and small sums shared by the preview screens of the production lines.
public static class FabText
{
    public static string Tonnes(double t, int decimals = 1) => t.ToString("N" + decimals, Fmt.French) + Fmt.Nbsp + "t";

    public static string Minutes(double minutes)
    {
        var m = (int)Math.Round(minutes);
        return m < 60 ? $"{m}{Fmt.Nbsp}min" : $"{m / 60}{Fmt.Nbsp}h{Fmt.Nbsp}{m % 60:00}";
    }

    // What the line should have made in the time it was open.
    public static double TargetT(IEnumerable<FabPoste> postes) => postes.Sum(p => p.Line.DayTargetT / 1440 * p.OpenMinutes);

    // The target of several lines: weighted as their TRS is (theoretical tonnage).
    public static double? TrsTarget(IReadOnlyCollection<FabPoste> postes)
        => postes.Sum(p => p.TheoreticalT) is > 0 and var theory ? postes.Sum(p => p.Line.TrsTarget * p.TheoreticalT) / theory : null;

    // Stylesheet of the machine drawings, a new address for each build.
    public static readonly string MachinesCss = "_content/Spiga.UI/spiga-demo-machines.css?v=" + typeof(FabText).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];

    // « CC1 », « PL2 »: the short name of a machine line.
    public static string Code(FabLine line) => line.Id[1..];

    // Green from 75 %, orange from 60 %: the thresholds of the plant.
    public static string TrsCss(double? trs) => trs is { } t ? Pilotage.Class(Pilotage.OfTrs(t)) : "nd";

    public static string StateCss(FabState state) => state switch { FabState.Marche => "run", FabState.Arret => "bad", FabState.Planifie => "plan", _ => "wait" };

    public static string StateWord(FabState state) => state switch { FabState.Marche => "En marche", FabState.Arret => "À l'arrêt", FabState.Planifie => "Arrêt planifié", _ => "En attente" };

    // Under the limit; close to it; over it.
    public static string HumidityCss(double? humidity, double max)
        => humidity is not { } h ? "nd" : Math.Round(h, 1) > max ? "bad" : h > max - 0.15 ? "warn" : "ok";

    public static string WasteCss(double? percent) => percent switch { null => "nd", > 2 => "bad", > 1.5 => "warn", _ => "ok" };

    public static string SheetLabel(FabSheetState state) => state switch
    {
        FabSheetState.EnCours => "Poste en cours",
        FabSheetState.ASaisir => "À saisir",
        FabSheetState.AValider => "À valider",
        _ => "Validée",
    };

    public static string SheetCss(FabSheetState state) => state switch
    {
        FabSheetState.EnCours => "acc",
        FabSheetState.ASaisir => "bad",
        FabSheetState.AValider => "warn",
        _ => "ok",
    };

    public static string SheetShort(FabSheetState state) => state switch
    {
        FabSheetState.EnCours => "En cours",
        FabSheetState.ASaisir => "À saisir",
        FabSheetState.AValider => "À valider",
        _ => "Validée",
    };

    // The colour of the cause's family, as on the maintenance screens (.cause-dot).
    public static string FamilyClass(string? causeCode) => FabCauses.Find(causeCode)?.Family switch
    {
        CauseFamily.Panne => "panne",
        CauseFamily.Process => "process",
        CauseFamily.Organisation => "orga",
        CauseFamily.Planifie => "planifie",
        _ => "none",
    };

    public static string PresenceWord(FabPresence state) => state switch
    {
        FabPresence.Present => "Présent",
        FabPresence.Retard => "Retard",
        FabPresence.Absent => "Absent",
        _ => "Congé",
    };

    public static string PresenceCss(FabPresence state) => state switch { FabPresence.Present => "ok", FabPresence.Retard => "warn", FabPresence.Absent => "bad", _ => "acc" };

    public static string Presence(FabAttendance a)
        => $"{a.Person.Name} : {PresenceWord(a.State).ToLower(Fmt.French)}{(a.LateMinutes > 0 ? $" de {a.LateMinutes} min" : "")}{(a.Replacement is { } r ? $", remplacé par {r.Name}" : "")}";
}
