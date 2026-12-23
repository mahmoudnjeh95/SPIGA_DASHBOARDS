using SpigaDashboards.App.Services;
using System.Globalization;

namespace SpigaDashboards.App.Models;

// One value of Paramètres that is not the same in two versions of the shared
// settings, in the words of the page. Apply writes the new value alone into
// other settings: how the changes of one person are put on top of another's.
public sealed record SharedChange(string Key, string Label, string Before, string After, Action<SharedSettings> Apply);

// What changed between two versions of the shared settings, value by value:
// for the audit trail, for « modifié entre-temps par... », and to reapply.
// Both must be complete (SharedSettings.CompletedWith).
public static class SharedSettingsChanges
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private const string None = "—";

    public static List<SharedChange> Between(SharedSettings before, SharedSettings after, Func<string, string>? nameOf = null)
    {
        nameOf ??= id => id;
        var changes = new List<SharedChange>();
        // copy: `after` is still being edited by its owner when the change is applied.
        after = after.Clone();

        void Value(string key, string label, string old, string now, Action<SharedSettings> apply)
        {
            if (old != now)
                changes.Add(new SharedChange(key, label, old, now, apply));
        }
        void PerMachine<T>(string key, string label, Func<SharedSettings, Dictionary<string, T>?> of, Func<T, string> text)
        {
            var (a, b) = (of(before) ?? new(), of(after) ?? new());
            foreach (var id in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
                Value($"{key}:{id}", $"{label} · {nameOf(id)}",
                    a.TryGetValue(id, out var x) ? text(x) : None, b.TryGetValue(id, out var y) ? text(y) : None,
                    s =>
                    {
                        if (of(s) is not { } target)
                            return;
                        if (b.TryGetValue(id, out var value))
                            target[id] = value;
                        else
                            target.Remove(id);
                    });
        }

        PerMachine("trs", "TRS cible", s => s.MachineTrsTargets, Percent);
        PerMachine("tolerance", "Tolérance TRS", s => s.MachineTrsTolerances, Percent);
        PerMachine("poids", "Limites d'écart de poids", s => s.MachineWeightBands, Band);

        foreach (var (machine, weight) in Rates(before).Union(Rates(after)).OrderBy(r => r.Machine, StringComparer.Ordinal).ThenBy(r => r.Weight))
        {
            var now = Rate(after, machine, weight);
            Value($"cadence:{machine}:{weight.ToString(CultureInfo.InvariantCulture)}",
                $"Cadence {(machine.Length == 0 ? "de toutes les machines" : "· " + nameOf(machine))} · {Number(weight)} g",
                RateText(Rate(before, machine, weight)), RateText(now), s =>
                {
                    s.NominalRates.RemoveAll(r => (r.MachineId ?? "") == machine && r.WeightGrams == weight);
                    if (now != null)
                        s.NominalRates.Add(now);
                });
        }

        foreach (var start in before.PlannedBreaks.Concat(after.PlannedBreaks).Select(b => b.Start).Distinct().Order())
        {
            var now = after.PlannedBreaks.Where(b => b.Start == start).ToList();
            Value($"pause:{start}", $"Pause de {start:hh\\:mm}", BreakText(before.PlannedBreaks.Where(b => b.Start == start)), BreakText(now), s =>
            {
                s.PlannedBreaks.RemoveAll(b => b.Start == start);
                s.PlannedBreaks.AddRange(now);
            });
        }
        Value("seuil", "Seuil d'arrêt", before.StopThresholdMinutes + " min", after.StopThresholdMinutes + " min",
            s => s.StopThresholdMinutes = after.StopThresholdMinutes);
        Value("debut", "Début des données", Day(before.DataStartDate), Day(after.DataStartDate), s => s.DataStartDate = after.DataStartDate);

        for (var i = 0; i < Math.Max(before.TeamRotation.TeamNames.Length, after.TeamRotation.TeamNames.Length); i++)
        {
            var index = i;
            var now = after.TeamRotation.TeamNames.ElementAtOrDefault(i) ?? "";
            Value($"equipe:{i}", $"Nom de l'équipe {i + 1}", before.TeamRotation.TeamNames.ElementAtOrDefault(i) ?? "", now, s =>
            {
                if (index < s.TeamRotation.TeamNames.Length)
                    s.TeamRotation.TeamNames[index] = now;
            });
        }
        // With the same names on both sides: a renamed team is not a new roster.
        Value("rotation", "Rotation des équipes", Rotation(before.TeamRotation, after.TeamRotation.TeamNames),
            Rotation(after.TeamRotation, after.TeamRotation.TeamNames), s =>
            {
                s.TeamRotation.RotationStartDate = after.TeamRotation.RotationStartDate;
                s.TeamRotation.Pattern = after.TeamRotation.Pattern;
                s.TeamRotation.Earlier = after.TeamRotation.Earlier;
            });

        Value("duree", "Durée par défaut d'une diapositive", before.SlideDurationSeconds + " s", after.SlideDurationSeconds + " s",
            s => s.SlideDurationSeconds = after.SlideDurationSeconds);
        Value("alerte", "Alerte des arrêts sur les écrans web", OnOff(before.ShowWebStopAlerts), OnOff(after.ShowWebStopAlerts),
            s => s.ShowWebStopAlerts = after.ShowWebStopAlerts);
        var (oldWeb, newWeb) = SlidesText(before.WebSlides, after.WebSlides);
        Value("diapositives-web", "Diapositives du tableau de bord web", oldWeb, newWeb, s => s.WebSlides = after.WebSlides);
        var (oldKiosk, newKiosk) = SlidesText(before.Slides, after.Slides);
        Value("diapositives", "Diapositives du kiosque", oldKiosk, newKiosk, s => s.Slides = after.Slides);
        Value("lignes", "Lignes du tableau de bord", LinesText(before.DashboardLines), LinesText(after.DashboardLines),
            s => s.DashboardLines = after.DashboardLines);

        void Colour(string key, string label, Func<ColorThresholds, double> get, Action<ColorThresholds, double> set)
            => Value("couleur:" + key, "Couleurs · " + label, Percent(get(before.Colors!)), Percent(get(after.Colors!)), s => set(s.Colors!, get(after.Colors!)));
        if (before.Colors != null && after.Colors != null)
        {
            Colour("trs", "TRS, orange à partir de (part de la cible)", c => c.TrsWarningPercentOfTarget, (c, v) => c.TrsWarningPercentOfTarget = v);
            Colour("dispo-vert", "Disponibilité, vert", c => c.AvailabilityGood, (c, v) => c.AvailabilityGood = v);
            Colour("dispo-orange", "Disponibilité, orange", c => c.AvailabilityWarning, (c, v) => c.AvailabilityWarning = v);
            Colour("perf-vert", "Performance, vert", c => c.PerformanceGood, (c, v) => c.PerformanceGood = v);
            Colour("perf-orange", "Performance, orange", c => c.PerformanceWarning, (c, v) => c.PerformanceWarning = v);
            Colour("perf-haut", "Performance, orange au-dessus de", c => c.PerformanceHigh, (c, v) => c.PerformanceHigh = v);
            Colour("qualite-vert", "Conformité, vert", c => c.QualityGood, (c, v) => c.QualityGood = v);
            Colour("qualite-orange", "Conformité, orange", c => c.QualityWarning, (c, v) => c.QualityWarning = v);
        }
        if (before.StopTicker is { } t && after.StopTicker is { } u)
        {
            Value("barre:vitesse", "Barre des arrêts · vitesse", t.SpeedPixelsPerSecond + " px/s", u.SpeedPixelsPerSecond + " px/s",
                s => s.StopTicker!.SpeedPixelsPerSecond = u.SpeedPixelsPerSecond);
            Value("barre:panne", "Barre des arrêts · panne", t.PanneColor, u.PanneColor, s => s.StopTicker!.PanneColor = u.PanneColor);
            Value("barre:autre", "Barre des arrêts · autre cause", t.OtherColor, u.OtherColor, s => s.StopTicker!.OtherColor = u.OtherColor);
            Value("barre:planifie", "Barre des arrêts · planifié", t.PlannedColor, u.PlannedColor, s => s.StopTicker!.PlannedColor = u.PlannedColor);
            Value("barre:texte", "Barre des arrêts · texte", t.TextColor, u.TextColor, s => s.StopTicker!.TextColor = u.TextColor);
        }
        return changes;
    }

    private static IEnumerable<(string Machine, double Weight)> Rates(SharedSettings s) => s.NominalRates.Select(r => (r.MachineId ?? "", r.WeightGrams));

    private static NominalRateEntry? Rate(SharedSettings s, string machine, double weight)
        => s.NominalRates.FirstOrDefault(r => (r.MachineId ?? "") == machine && r.WeightGrams == weight);

    private static string RateText(NominalRateEntry? r)
        => r == null ? None : $"{(r.RatePerMinute > 0 ? Number(r.RatePerMinute) + " sacs/min" : "sans cadence")} · sachet vide {Number(r.TareGrams)} g";

    private static string BreakText(IEnumerable<PlannedBreak> breaks)
        => string.Join(" + ", breaks.Select(b => b.DurationMinutes + " min")) is { Length: > 0 } text ? text : None;

    private static string Number(double value) => value.ToString("0.##", French);
    private static string Percent(double value) => Number(value) + " %";
    private static string Day(DateTime day) => day.ToString("dd/MM/yyyy", French);

    // « depuis le » a day already begun, « à partir du » a day to come.
    public static string Since(DateTime day)
    {
        var now = DateTime.Now;
        return (day.Date <= TeamScheduleService.GetShiftDate(now, KpiCalculator.CurrentShiftId(now)) ? "depuis le " : "à partir du ") + Day(day);
    }

    private static string OnOff(bool? on) => on == false ? "masquée" : "affichée";

    private static string Band(WeightBand b)
        => $"au-dessus : vert {Percent(b.OverGood)}, orange {Percent(b.OverWarning)} ; en dessous : vert {Percent(b.UnderWarning)}, orange {Percent(b.UnderBad)}";

    // "Jour 1 : 01/11/2026 · J1 C/D/A, J2 B/C/D…" (Matin/Après-midi/Nuit),
    // and the earlier ones with their last day.
    public static string Rotation(TeamRotationSettings r, string[] names)
    {
        string Team(List<TeamRosterEntry> pattern, int day, int shift)
            => pattern.FirstOrDefault(p => p.CycleDay == day && p.ShiftId == shift) is { } e ? names.ElementAtOrDefault(e.TeamIndex) ?? "?" : "repos";
        string One(DateTime start, List<TeamRosterEntry> pattern) => $"jour 1 le {Day(start)} · " + string.Join(", ",
            pattern.Select(p => p.CycleDay).Distinct().Order().Select(d => $"J{d + 1} {Team(pattern, d, 1)}/{Team(pattern, d, 2)}/{Team(pattern, d, 3)}"));
        var earlier = (r.Earlier ?? new()).OrderBy(e => e.Until).ToList();
        return (earlier.Count > 0 ? $"{Since(earlier[^1].Until)} : " : "") + One(r.RotationStartDate, r.Pattern)
               + string.Concat(earlier.AsEnumerable().Reverse().Select(e => $" ; avant le {Day(e.Until)} : {One(e.RotationStartDate, e.Pattern)}"));
    }

    // Only the slides that changed, and the order when it did.
    private static (string, string) SlidesText(List<SlideSetting>? before, List<SlideSetting>? after)
    {
        var (a, b) = (before ?? new(), after ?? new());
        string State(SlideSetting? s) => s == null ? "par défaut" : !s.Enabled ? "masquée" : s.DurationSeconds is int d ? $"{d} s" : "affichée";
        var (old, now) = (new List<string>(), new List<string>());
        foreach (var key in a.Select(s => s.Key).Union(b.Select(s => s.Key)))
        {
            var (x, y) = (State(a.FirstOrDefault(s => s.Key == key)), State(b.FirstOrDefault(s => s.Key == key)));
            if (x == y || a.Count == 0 && y == "affichée")
                continue;
            old.Add($"{key} : {x}");
            now.Add($"{key} : {y}");
        }
        var (orderA, orderB) = (a.Select(s => s.Key).ToList(), b.Select(s => s.Key).ToList());
        if (!orderA.SequenceEqual(orderB))
        {
            old.Add("ordre : " + (a.Count == 0 ? "par défaut" : string.Join(", ", orderA)));
            now.Add("ordre : " + (b.Count == 0 ? "par défaut" : string.Join(", ", orderB)));
        }
        return (string.Join(" · ", old), string.Join(" · ", now));
    }

    private static string LinesText(List<DashboardLine>? lines)
        => string.Join(" ; ", (lines ?? new()).Select(l => $"{l.Name} ({Machine.SectorLabel(l.Sector)}) : {string.Join(", ", l.MachineIds)}"
            + (l.PlannedMachines.Count > 0 ? $" + en préparation {string.Join(", ", l.PlannedMachines)}" : "")));
}
