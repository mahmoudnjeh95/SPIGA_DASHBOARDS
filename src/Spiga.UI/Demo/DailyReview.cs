using Spiga.Core;
using Spiga.Core.Plant;
using Spiga.UI.Services;

namespace Spiga.UI.Demo;

// A cell of the Daily, drawn on the screen and written in the Excel file.
// Css: ok, warn, bad (judged), tx (text), u (reference), "" (followed only).
public sealed record DailyCell(string Text, double? Value = null, string Css = "", int Decimals = 0, string? Hint = null, string? Href = null)
{
    public static DailyCell Say(string text, string css = "tx", string? hint = null) => new(text, null, css, 0, hint);
    public static DailyCell Num(double? value, int decimals = 0, string css = "", string? hint = null)
        => value is { } v ? new(v.ToString("N" + decimals, Fmt.French), v, css, decimals, hint) : NotTyped;
    // Never a green for want of a figure.
    public static readonly DailyCell NotTyped = new("n/s", null, "ns", 0, "Non saisi");
}

public sealed record DailyTable(string Name, string Title, string Note, IReadOnlyList<string> Heads, IReadOnlyList<IReadOnlyList<DailyCell>> Rows, bool Total = false);

// Css nd: not typed.
public sealed record DailyLight(string Name, string Css, string Word, string Detail);

// Something the meeting has to settle, or a control that is fine (Level Vert).
public sealed record DailyDecision(string Indicator, string Value, PilotLevel Level, string Decision, string Owner, string Due);

// The daily review as the plant's workbook puts it: what to decide, yesterday
// by line, tomorrow, the month. Simulated figures, demonstration only.
public sealed record DailyReview(string Headline, PilotLevel HeadLevel, IReadOnlyList<DailyLight> Lights, IReadOnlyList<DailyDecision> Decisions, IReadOnlyList<DailyTable> Tables)
{
    public DailyTable Table(string name) => Tables.First(t => t.Name == name);

    private static string T(double t, int decimals = 0) => Fmt.Num(t, decimals) + Fmt.Nbsp + "t";
    private static string Css(PilotLevel level) => Pilotage.Class(level);

    // week: the seven days up to the one reviewed.
    public static DailyReview Of(FabricationDemo fab, IReadOnlyList<DailyDay> week)
    {
        var day = week[^1];
        var month = Pilotage.Month(fab, lines: true);
        var families = Pilotage.Month(fab);
        var stops = fab.Stops(day.Date, day.Date);
        var exports = fab.Exports();
        var actions = fab.Actions();
        var left = Pilotage.DaysLeft(fab);
        var monthEnd = new DateTime(fab.Today.Year, fab.Today.Month, 1).AddMonths(1).AddDays(-1);

        var yesterday = Yesterday(fab, week, stops);
        var (load, worst) = Load(fab, families, exports, left, monthEnd);
        var tables = new List<DailyTable>
        {
            yesterday, Means(day), load, Program(fab), Stoppages(fab), Export(fab, exports),
            Pace(month, left), Range(month), Days(fab, week),
        };

        // ---------- what has to be settled ----------
        var total = month[^1];
        var kpi = day.Kpi();
        var late = exports.Where(e => e.State(fab.Today) == ExportState.EnRetard).ToList();
        var risky = exports.Where(e => e.State(fab.Today) == ExportState.ARisque).ToList();
        var missing = day.Postes.Count(p => p.Sheet == FabSheetState.ASaisir);
        var wet = day.Postes.Where(p => Math.Round(p.Humidity, 1) > p.Line.HumidityMax).ToList();
        var behind = month.SkipLast(1).Where(m => m.Status is "ACCÉLÉRER" or "HORS DE PORTÉE").ToList();
        var low = fab.Groups.Select(g => (Group: g, Trs: FabKpi.Of(day.Postes.Where(p => g.Has(p.Line.Id))).Trs)).Where(x => x.Trs < FabricationDemo.TrsGoal).OrderBy(x => x.Trs).ToList();
        var overdue = actions.Count(a => !a.Done && a.Due.Date < fab.Today);
        var staff = day.Site.Planned > 0 ? 100.0 * day.Site.Present / day.Site.Planned : 100;
        var cover = Math.Min(day.Site.SemolinaDays, day.Site.PackagingDays);
        var toGo = day.Postes.Sum(p => p.Tonnes) / fab.Lines.Sum(l => l.DayTargetT) * 100;
        var longest = Pilotage.MainCause(stops, fab.Now);

        var decisions = new List<DailyDecision>
        {
            new("Objectif du mois", total.RemainingT <= 0 ? "atteint" : $"{Fmt.Num(total.RequiredTpd)} t/j requises, {Fmt.Num(total.RecentTpd)} réalisées", LevelOf(total.Status),
                LevelOf(total.Status) == PilotLevel.Vert ? "Maintenir le rythme" : total.Status == "HORS DE PORTÉE" ? "Arbitrer : objectif, heures supplémentaires ou report" : "Identifier la ligne à renforcer (onglet Mois)", "Directeur d'usine", "Aujourd'hui"),
            new("Lignes à accélérer", behind.Count == 0 ? "aucune" : string.Join(", ", behind.Select(b => b.Atelier)), behind.Count == 0 ? PilotLevel.Vert : behind.Any(b => b.Status == "HORS DE PORTÉE") ? PilotLevel.Rouge : PilotLevel.Orange,
                behind.Count == 0 ? "" : "Établir un plan de rattrapage par ligne", "Resp. production", "Aujourd'hui"),
            new("Production d'hier", $"{Fmt.Num(toGo)} % de l'objectif", Pilotage.OfTarget(toGo),
                longest is { } c ? $"Cause principale d'arrêt : {c.Cause} ({FabText.Minutes(c.Minutes)})" : "", "Resp. production", "Aujourd'hui"),
            new("TRS sous la cible", low.Count == 0 ? "aucune ligne" : string.Join(", ", low.Select(l => $"{l.Group.Id} {Fmt.Pct(l.Trs, 0)}")), low.Count == 0 ? PilotLevel.Vert : low.Any(l => l.Trs < FabricationDemo.TrsFloor) ? PilotLevel.Rouge : PilotLevel.Orange,
                low.Count == 0 ? "" : $"Traiter la cause principale de {low[0].Group.Name}", "Chefs de ligne", "J+1"),
            new("Humidité hors limite", wet.Count == 0 ? "aucun poste" : $"{Plural.Of(wet.Count, "poste")} ({string.Join(", ", wet.Select(p => FabText.Code(p.Line)).Distinct())})", wet.Count == 0 ? PilotLevel.Vert : wet.Count > 2 ? PilotLevel.Rouge : PilotLevel.Orange,
                wet.Count == 0 ? "" : "Statuer sur le lot : libération, reséchage ou blocage", "Qualité", "Avant expédition"),
            new("Fiches de poste manquantes", missing == 0 ? "aucune" : $"{missing} sur {day.Postes.Count}", missing == 0 ? PilotLevel.Vert : missing > 8 ? PilotLevel.Rouge : PilotLevel.Orange,
                missing == 0 ? "" : "Compléter les fiches : TRS et déchets provisoires", "Chefs de ligne", "Avant midi"),
            new("Commandes export en retard", late.Count == 0 ? "aucune" : $"{late.Count} · reste {T(late.Sum(e => e.RemainingT))}", late.Count == 0 ? PilotLevel.Vert : PilotLevel.Rouge,
                late.Count == 0 ? "" : $"Convenir d'une date avec le client et lancer en priorité ({string.Join(", ", late.Select(e => e.No))})", "Planning", "Aujourd'hui"),
            new("Commandes export à risque", risky.Count == 0 ? "aucune" : $"{risky.Count} · reste {T(risky.Sum(e => e.RemainingT))}", risky.Count == 0 ? PilotLevel.Vert : PilotLevel.Orange,
                risky.Count == 0 ? "" : "Cadence insuffisante : avancer la mise en production", "Planning", "J+2"),
            new("Charge d'ici la fin du mois", $"{Fmt.Num(worst.Percent)} % ({worst.Family})", worst.Percent > 100 ? PilotLevel.Rouge : worst.Percent > 90 ? PilotLevel.Orange : PilotLevel.Vert,
                worst.Percent > 90 ? "Reporter une partie du besoin local ou renforcer la capacité" : "", "Planning", "Aujourd'hui"),
            new("Couverture semoule et emballage", $"{Fmt.Num(day.Site.SemolinaDays, 1)} j · {Fmt.Num(day.Site.PackagingDays, 1)} j", Pilotage.Below(cover, 5, 3), cover < 5 ? "Confirmer la prochaine livraison" : "", "Approvisionnement", "Aujourd'hui"),
            new("Effectif", $"{day.Site.Present} présents sur {day.Site.Planned}", Pilotage.Below(staff, 95, 85), staff < 95 ? "Affecter des remplaçants aux prochains postes" : "", "Chef de fabrication", "Aujourd'hui"),
            new("Actions en retard", overdue == 0 ? "aucune" : overdue.ToString(), overdue == 0 ? PilotLevel.Vert : actions.Any(a => !a.Done && a.Discussed >= 3) ? PilotLevel.Rouge : PilotLevel.Orange,
                overdue == 0 ? "" : "Clôturer ou redéfinir l'échéance et le responsable", "Animateur du Daily", "Pendant la réunion"),
        };

        DailyLight Light(string name, string detail, bool typed, params string[] of)
        {
            var level = decisions.Where(d => of.Contains(d.Indicator)).Select(d => d.Level).DefaultIfEmpty(PilotLevel.Vert).Max();
            // A figure is missing: it may not be green.
            return !typed && level == PilotLevel.Vert ? new(name, "nd", "Provisoire", detail) : new(name, Css(level), Pilotage.Word(level), detail);
        }
        var accidents = day.Site.Accidents > 0 ? PilotLevel.Rouge : day.Site.NearMisses > 0 ? PilotLevel.Orange : PilotLevel.Vert;
        var lights = new[]
        {
            new DailyLight("Sécurité", Css(accidents), Pilotage.Word(accidents), $"{day.Site.Accidents} accident · {Plural.Of(day.Site.NearMisses, "presqu'accident")}"),
            Light("Qualité", missing > 0 ? $"{Plural.Of(missing, "fiche manquante", "fiches manquantes")} · déchets {Fmt.SharePct(kpi.WastePercent)}" : $"déchets {Fmt.SharePct(kpi.WastePercent)} · {(wet.Count == 0 ? "humidité conforme" : Plural.Of(wet.Count, "poste") + " hors limite d'humidité")}", missing == 0, "Humidité hors limite"),
            Light("Livraison", $"{late.Count} en retard · {risky.Count} à risque · charge max {Fmt.Num(worst.Percent)} %", true, "Commandes export en retard", "Commandes export à risque", "Charge d'ici la fin du mois"),
            Light("Productivité", $"{Fmt.Num(toGo)} % de l'objectif · TRS {Fmt.Pct(kpi.Trs, 0)}", missing == 0, "Production d'hier", "TRS sous la cible"),
            Light("Équipe et appro", $"{Fmt.Num(staff)} % présents · semoule {Fmt.Num(day.Site.SemolinaDays, 1)} j", true, "Effectif", "Couverture semoule et emballage"),
        };

        var headline = total.Status switch
        {
            "ATTEINT" => $"Objectif du mois atteint : {T(total.DoneT)} pour {T(total.TargetT)}.",
            "OK" => $"Objectif du mois atteignable : {Fmt.Num(total.RequiredTpd)} t/j requises, {Fmt.Num(total.RecentTpd)} t/j réalisées sur 7 jours.",
            var status => $"Objectif du mois {status.ToLower(Fmt.French)} : {Fmt.Num(total.RequiredTpd)} t/j requises, {Fmt.Num(total.RecentTpd)} t/j réalisées sur 7 jours. Reste {T(total.RemainingT)} en {Fmt.Num(left, 1)} jours.",
        };
        return new(headline, LevelOf(total.Status), lights, decisions.OrderByDescending(d => d.Level).ToList(), tables);
    }

    private static PilotLevel LevelOf(string status) => status switch { "HORS DE PORTÉE" => PilotLevel.Rouge, "ACCÉLÉRER" or "TENDU" => PilotLevel.Orange, _ => PilotLevel.Vert };

    // ---------- yesterday ----------

    private static DailyTable Yesterday(FabricationDemo fab, IReadOnlyList<DailyDay> week, IReadOnlyList<FabStop> stops)
    {
        IReadOnlyList<DailyCell> Row(string name, string? href, Func<FabLine, bool> of, bool total = false)
        {
            var postes = week[^1].Postes.Where(p => of(p.Line)).ToList();
            var (kpi, target) = (FabKpi.Of(postes), fab.Lines.Where(of).Sum(l => l.DayTargetT));
            var three = week.TakeLast(3).ToList();
            var mean = three.SelectMany(d => d.Postes).Where(p => of(p.Line)).Sum(p => p.Tonnes) / three.Count / target * 100;
            var typed = postes.Count(p => p.Sheet != FabSheetState.ASaisir);
            // The factors that come from the sheets are not judged before all are there.
            var whole = typed == postes.Count;
            string Judged(string css) => whole ? css : "prov";
            var hint = whole ? null : "Provisoire : fiche manquante";
            var cause = Pilotage.MainCause(stops.Where(s => of(fab.Line(s.LineId))), fab.Now);
            var percent = kpi.Tonnes / target * 100;
            var max = fab.Lines.First(of).HumidityMax;
            return new DailyCell[]
            {
                new(name, Css: "n", Href: href), DailyCell.Num(kpi.Tonnes, 1), DailyCell.Num(target, 0, "u"), DailyCell.Num(percent, 0, Css(Pilotage.OfTarget(percent))), DailyCell.Num(mean, 0, Css(Pilotage.OfTarget(mean))),
                DailyCell.Num(kpi.Trs, 0, Judged(FabText.TrsCss(kpi.Trs)), hint), DailyCell.Num(kpi.Dispo), DailyCell.Num(kpi.Perf), DailyCell.Num(kpi.Qualite, 1, "", hint),
                DailyCell.Num(kpi.StopMinutes), DailyCell.Say(cause is { } c ? $"{c.Cause} ({Fmt.Num(c.Minutes)} min)" : "Aucun arrêt"),
                DailyCell.Num(kpi.WastePercent, 2, Judged(FabText.WasteCss(kpi.WastePercent)), hint),
                total ? DailyCell.Say("", "") : DailyCell.Num(kpi.Humidity, 1, kpi.Humidity is { } h ? Css(DailySheet.Humidity(h, max)) : ""),
                DailyCell.Say($"{typed}/{postes.Count}", whole ? "v ok" : "v warn", whole ? "Toutes les fiches sont saisies" : "Fiches à saisir par les chefs de ligne"),
            };
        }
        var rows = fab.Groups.Select(g => Row(g.Name, "fabrication/lignes?ligne=" + g.Id, l => g.Has(l.Id))).Append(Row("Total usine", null, _ => true, true)).ToList();
        return new("Hier", "Résultats par ligne", "Les résultats de PC1 et PC2, ainsi que de PL1 et PL2, sont cumulés. Les valeurs en italique sont provisoires : fiche de poste manquante.",
            new[] { "Ligne", "Prod.\nt", "Cible\nt", "% cible", "% cible\n3 jours", "TRS\n%", "Dispo.\n%", "Perf.\n%", "Qualité\n%", "Arrêts\nmin", "Cause n° 1", "Déchets\n%", "Humidité\n%", "Fiches\nsaisies" }, rows, true);
    }

    private static DailyTable Means(DailyDay day)
    {
        var s = day.Site;
        var staff = s.Planned > 0 ? 100.0 * s.Present / s.Planned : 100;
        var (kwh, steam) = (EnergyDemo.KwhPerT(day.Energy), EnergyDemo.SteamPerT(day.Energy));
        return new("Moyens", "Approvisionnement, qualité, équipe, énergie", "",
            new[] { "Semoule\njours", "Emballage\njours", "Présents /\nprévus", "Préventif\nréalisé %", "Produit\nbloqué t", "Réclamations\nouvertes", "Électricité\nkWh/t", "Vapeur\nt/t" },
            new IReadOnlyList<DailyCell>[] { new[]
            {
                DailyCell.Num(s.SemolinaDays, 1, Css(Pilotage.Below(s.SemolinaDays, 5, 3))), DailyCell.Num(s.PackagingDays, 1, Css(Pilotage.Below(s.PackagingDays, 5, 3))),
                DailyCell.Say($"{s.Present} / {s.Planned}", "v " + Css(Pilotage.Below(staff, 95, 85))), DailyCell.Num(s.Preventive, 0, Css(Pilotage.Below(s.Preventive, 95, 85))),
                DailyCell.Num(s.BlockedT, 1, s.BlockedT > 0 ? "warn" : "ok"), DailyCell.Num(s.Complaints, 0, s.Complaints > 0 ? "warn" : "ok"),
                DailyCell.Num(kwh, 0, kwh is { } k ? Css(EnergyDemo.Judge(Math.Round(k), EnergyDemo.KwhTarget)) : ""), DailyCell.Num(steam, 3, steam is { } v ? Css(EnergyDemo.Judge(Math.Round(v, 3), EnergyDemo.SteamTarget)) : ""),
            } });
    }

    // ---------- tomorrow ----------

    private static (DailyTable, (string Family, double Percent)) Load(FabricationDemo fab, IReadOnlyList<MonthForecast> families, IReadOnlyList<ExportOrder> exports, double left, DateTime monthEnd)
    {
        var needs = fab.Needs();
        var lines = Ateliers.All.Select(a =>
        {
            var local = needs.Where(n => n.Article.Atelier == a).Sum(n => Math.Max(0, n.NeedT - n.DoneT));
            var export = exports.Where(e => e.Atelier == a && e.Due <= monthEnd).Sum(e => e.RemainingT);
            return (Name: a, Local: local, Export: export, Pace: families.First(f => f.Atelier == a).RecentTpd);
        }).ToList();
        IReadOnlyList<DailyCell> Row(string name, double local, double export, double pace)
        {
            var percent = pace * left > 0 ? (local + export) / (pace * left) * 100 : 0;
            var (word, css) = percent > 100 ? ("SURCHARGE", "bad") : percent > 90 ? ("TENDU", "warn") : ("OK", "ok");
            return new DailyCell[] { new(name, Css: "n"), DailyCell.Num(local), DailyCell.Num(export), DailyCell.Num(local + export), DailyCell.Num(pace), DailyCell.Num(left, 1, "u"), DailyCell.Num(pace * left), DailyCell.Num(percent, 0, css), DailyCell.Say(word, "v " + css) };
        }
        var worst = lines.Select(l => (l.Name, Percent: l.Pace * left > 0 ? (l.Local + l.Export) / (l.Pace * left) * 100 : 0)).MaxBy(l => l.Percent);
        return (new("Charge", "Charge et capacité d'ici la fin du mois", "Charge : reste du besoin local et des commandes export dues avant la fin du mois. Capacité : rythme des 7 derniers jours.",
            new[] { "Famille", "Reste local\nt", "Reste export\nt", "Charge\nt", "Rythme 7 j\nt/j", "Jours\nrestants", "Capacité\nt", "Taux\n%", "Statut" },
            lines.Select(l => Row(l.Name, l.Local, l.Export, l.Pace)).Append(Row("Total usine", lines.Sum(l => l.Local), lines.Sum(l => l.Export), lines.Sum(l => l.Pace))).ToList(), true), worst);
    }

    private static DailyTable Program(FabricationDemo fab)
        => new("Programme", "Programme des deux prochains jours", "", new[] { "Machine", "Aujourd'hui", "Demain", "Prévu\nt/j", "À préparer" },
            fab.Plan(2).GroupBy(p => p.Line).Select(g => (IReadOnlyList<DailyCell>)new DailyCell[]
            {
                new(g.Key.Name, Css: "n"), DailyCell.Say(g.First().Article.Name), DailyCell.Say(g.Last().Article.Name), DailyCell.Num(g.Last().PlannedT),
                g.Last().Changes ? DailyCell.Say("Changement de produit", "tx warn") : DailyCell.Say("", ""),
            }).ToList());

    private static DailyTable Stoppages(FabricationDemo fab)
        => new("Arrêts prévus", "Prochains arrêts planifiés", "", new[] { "Date et heure", "Machine", "Motif", "Durée\nmin" },
            fab.PlannedStops(days: 3).Take(6).Select(p => (IReadOnlyList<DailyCell>)new DailyCell[]
            {
                new(p.Start.ToString("ddd dd/MM HH:mm", Fmt.French), Css: "n"), DailyCell.Say($"{p.Equipment} {p.LineId[1..]}"), DailyCell.Say(FabCauses.Label(p.CauseCode)), DailyCell.Num((p.End - p.Start).TotalMinutes),
            }).ToList());

    private static DailyTable Export(FabricationDemo fab, IReadOnlyList<ExportOrder> exports)
        => new("Export", "Commandes export à surveiller", "À risque : échéance sous 10 jours et cadence récente insuffisante.",
            new[] { "Commande", "Client", "Famille", "Besoin\nt", "Réalisé\n%", "Reste\nt", "Date\nprévue", "Jours\nrestants", "Cadence\nrequise t/j", "Cadence\nrécente t/j", "Statut" },
            exports.Where(e => e.State(fab.Today) != ExportState.Soldee).OrderBy(e => e.Due ?? DateTime.MaxValue).Select(e =>
            {
                var (text, css) = Pilotage.Of(e.State(fab.Today));
                var days = e.Due is { } due ? (due.Date - fab.Today).TotalDays : (double?)null;
                var needed = days is { } d ? e.RemainingT / Math.Max(1, d) : (double?)null;
                return (IReadOnlyList<DailyCell>)new DailyCell[]
                {
                    new(e.No, Css: "n"), DailyCell.Say($"{e.Client} ({e.Country})"), DailyCell.Say(e.Atelier), DailyCell.Num(e.NeedT), DailyCell.Num(e.Percent), DailyCell.Num(e.RemainingT),
                    DailyCell.Say(e.Due?.ToString("dd/MM") ?? "à fixer", "u"), days is null ? DailyCell.Say("", "") : DailyCell.Num(days, 0, days < 0 ? "bad" : ""),
                    needed is null ? DailyCell.Say("", "") : DailyCell.Num(needed, 1), DailyCell.Num(e.RecentTpd, 1), DailyCell.Say(text, "v " + (css is "acc" or "" ? "" : css), e.Remark),
                };
            }).ToList());

    // ---------- the month ----------

    private static DailyTable Pace(IReadOnlyList<MonthForecast> month, double left)
        => new("Rythme", "Rythme de production requis", $"Effort : cadence requise divisée par celle des 7 derniers jours. Reste {Fmt.Num(left, 1)} jours, journée en cours incluse.",
            new[] { "Ligne", "Objectif\nt", "Réalisé\nt", "Reste\nt", "Requis\nt/j", "Réel 7 j\nt/j", "Effort", "Statut", "Action recommandée" },
            month.Select(m => (IReadOnlyList<DailyCell>)new DailyCell[]
            {
                new(m.Atelier == Pilotage.Whole ? "Total usine" : "Ligne " + m.Atelier, Css: "n"), DailyCell.Num(m.TargetT), DailyCell.Num(m.DoneT), DailyCell.Num(m.RemainingT), DailyCell.Num(m.RequiredTpd, 1), DailyCell.Num(m.RecentTpd, 1),
                DailyCell.Num(m.Effort, 2, Pilotage.StatusClass(m.Status)), DailyCell.Say(m.Status, "v " + Pilotage.StatusClass(m.Status)),
                DailyCell.Say(m.Status switch
                {
                    "ATTEINT" => "Objectif atteint", "OK" => "Maintenir le rythme", "TENDU" => "Marge réduite : limiter les arrêts de la ligne",
                    "ACCÉLÉRER" => $"Augmenter de {Fmt.Num(m.RequiredTpd - m.RecentTpd, 1)} t/j", _ => $"Déficit estimé à {T(Math.Max(0, m.TargetT - m.CentralT))} : arbitrage nécessaire",
                }),
            }).ToList(), true);

    private static DailyTable Range(IReadOnlyList<MonthForecast> month)
        => new("Fin de mois", "Projection de fin de mois", "Hypothèse basse : rythme le plus faible entre les 7 derniers jours et le mois. Hypothèse haute : rythme le plus élevé des deux, majoré de 3 %.",
            new[] { "Ligne", "Objectif\nt", "Bas\nt", "Central\nt", "Haut\nt", "Central\n% objectif", "Atteignable" },
            month.Select(m =>
            {
                var percent = m.TargetT > 0 ? m.CentralT / m.TargetT * 100 : 0;
                var (word, css) = m.LowT >= m.TargetT ? ("OUI", "ok") : m.HighT >= m.TargetT ? ("POSSIBLE", "warn") : ("NON", "bad");
                return (IReadOnlyList<DailyCell>)new DailyCell[]
                {
                    new(m.Atelier == Pilotage.Whole ? "Total usine" : "Ligne " + m.Atelier, Css: "n"), DailyCell.Num(m.TargetT, 0, "u"), DailyCell.Num(m.LowT), DailyCell.Num(m.CentralT), DailyCell.Num(m.HighT),
                    DailyCell.Num(percent, 0, Css(Pilotage.OfTarget(percent))), DailyCell.Say(word, "v " + css),
                };
            }).ToList(), true);

    private static DailyTable Days(FabricationDemo fab, IReadOnlyList<DailyDay> week)
    {
        var target = fab.Lines.Sum(l => l.DayTargetT);
        return new("7 jours", "Production des 7 derniers jours (tonnes)", "", new[] { "Jour" }.Concat(fab.Groups.Select(g => g.Id)).Concat(new[] { "Total", "% cible", "Fiches\nsaisies" }).ToList(),
            week.Select(d =>
            {
                var percent = d.Postes.Sum(p => p.Tonnes) / target * 100;
                var typed = d.Postes.Count(p => p.Sheet != FabSheetState.ASaisir);
                return (IReadOnlyList<DailyCell>)new[] { new DailyCell(d.Date.ToString("ddd dd/MM", Fmt.French), Css: "n") }
                    .Concat(fab.Groups.Select(g => d.Postes.Where(p => g.Has(p.Line.Id)).Sum(p => p.Tonnes) is var t ? DailyCell.Num(t, 1, Css(Pilotage.OfTarget(t / g.DayTargetT * 100))) : null!))
                    .Concat(new[] { DailyCell.Num(d.Postes.Sum(p => p.Tonnes), 1), DailyCell.Num(percent, 0, Css(Pilotage.OfTarget(percent))), DailyCell.Say($"{typed}/{d.Postes.Count}", typed == d.Postes.Count ? "v ok" : "v warn") }).ToList();
            }).ToList());
    }
}
