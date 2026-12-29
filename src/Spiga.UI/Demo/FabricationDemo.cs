using Spiga.Core.Plant;
using Spiga.Core.Security;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Demo;

// Preview of the next phase (demonstration site only): the couscous and pasta
// production lines, simulated. Everything is worked out from the line and the
// time: nothing is stored, the figures follow the clock for ever, and two
// screens asking for the same poste always show the same. No figure, client or
// order here is real; the line names are examples.
public static class Ateliers
{
    public const string Couscous = "Couscous";
    public const string Courtes = "Pâtes courtes";
    public const string Longues = "Pâtes longues";
    public static readonly IReadOnlyList<string> All = new[] { Couscous, Courtes, Longues };
}

public sealed record FabArticle(string Code, string Name, string Atelier);

public sealed record FabLine(
    string Id, string Name, string Atelier, double NominalTph, double TrsTarget, double HumidityMax, double DayTargetT, IReadOnlyList<FabArticle> Articles);

// What the plant calls a line: CC1 to CC4 are one machine each, PC and PL are
// two machines whose tonnage, target and TRS are followed together.
public sealed record FabGroup(string Id, string Name, string Atelier, IReadOnlyList<FabLine> Machines)
{
    public double DayTargetT => Machines.Sum(m => m.DayTargetT);
    public double TrsTarget => Machines[0].TrsTarget;
    public double HumidityMax => Machines[0].HumidityMax;
    public string Code => Id;
    public bool Has(string lineId) => Machines.Any(m => m.Id == lineId);
}

// End null: still going on. CauseCode null: waiting for its cause.
// Equipment: the part of the line that stopped. By: who declared it.
public sealed record FabStop(string LineId, string LineName, DateTime Start, DateTime? End, string? CauseCode, string Team, int ShiftId, DateTime ProductionDate,
    string Equipment = "", string? By = null)
{
    public bool Planned => FabCauses.Find(CauseCode)?.Family == CauseFamily.Planifie;
    public double MinutesAt(DateTime now) => Math.Max(0, ((End ?? now) - Start).TotalMinutes);
    public string Cause => CauseCode == null ? "À qualifier" : FabCauses.Label(CauseCode);
}

public enum FabSheetState { EnCours, ASaisir, AValider, Validee }

// One line over one poste, up to now when it is going on. TRS = D x P x Q,
// the application's formula: useful time / required time.
public sealed record FabPoste(
    FabLine Line, DateTime ProductionDate, int ShiftId, string Team, FabArticle Article, string OrderNo,
    double OpenMinutes, double StopMinutes, double Tonnes, double WasteKg, double Humidity, FabSheetState Sheet, string? Comment)
{
    public DateTime Start => Shifts.Start(ProductionDate, ShiftId);
    public double RunMinutes => Math.Max(0, OpenMinutes - StopMinutes);
    public double TheoreticalT => OpenMinutes / 60 * Line.NominalTph;
    public double GoodT => Math.Max(0, Tonnes - WasteKg / 1000);
    public FabKpi Kpi => FabKpi.Of(new[] { this });
}

// Sums first, then divides: never an average of percentages.
public sealed record FabKpi(double Tonnes, double WasteKg, double OpenMinutes, double StopMinutes, double? Dispo, double? Perf, double? Qualite, double? Trs, double? Humidity)
{
    // What goes to the silos.
    public double NetT => Math.Max(0, Tonnes - WasteKg / 1000);
    public double? WastePercent => Tonnes > 0 ? WasteKg / 1000 / Tonnes * 100 : null;

    public static FabKpi Of(IEnumerable<FabPoste> postes)
    {
        var list = postes.Where(p => p.OpenMinutes > 0).ToList();
        double open = list.Sum(p => p.OpenMinutes), stop = list.Sum(p => p.StopMinutes), t = list.Sum(p => p.Tonnes), waste = list.Sum(p => p.WasteKg);
        double theory = list.Sum(p => p.TheoreticalT), running = list.Sum(p => p.RunMinutes / 60 * p.Line.NominalTph), good = list.Sum(p => p.GoodT);
        return new FabKpi(t, waste, open, stop,
            open > 0 ? (open - stop) / open * 100 : null,
            running > 0 ? t / running * 100 : null,
            t > 0 ? good / t * 100 : null,
            theory > 0 ? good / theory * 100 : null,
            t > 0 ? list.Sum(p => p.Humidity * p.Tonnes) / t : null);
    }
}

public sealed record FabLive(FabLine Line, bool Running, DateTime Since, FabStop? Stop, double RateTph, double Humidity, FabPoste Poste);

public sealed record FabPoint(DateTime At, double? RateTph, double? Humidity);

public sealed record SageOrder(string No, FabArticle Article, string LineId, string LineName, string Destination, string? ExportNo,
    double LaunchedT, double ProducedT, double TodayT, DateTime Opened, DateTime Due)
{
    public double Percent => LaunchedT > 0 ? ProducedT / LaunchedT * 100 : 0;
    public double RemainingT => Math.Max(0, LaunchedT - ProducedT);
}

// Semi-finished product waiting for the conditionnement.
public sealed record FabSilo(string Atelier, double StockT, double CapacityT, double DayT)
{
    public double Percent => CapacityT > 0 ? StockT / CapacityT * 100 : 0;
    public double Days => DayT > 0 ? StockT / DayT : 0;
    // Full: the lines will stop. Nearly empty: the machines will.
    public string Css => Percent is > 92 or < 12 ? "bad" : Percent is > 82 or < 22 ? "warn" : "ok";
    public string Say => Percent > 82 ? "niveau élevé : risque d'arrêt des lignes" : Percent < 22 ? "niveau bas : risque de rupture au conditionnement" : "niveau normal";
}

// What a line sends to the silos on a day to come (or the one going on).
public sealed record FabPlan(FabLine Line, DateTime Day, FabArticle Article, double PlannedT, bool Changes);

// What the conditionnement can count on, by family.
public sealed record FabSupply(FabSilo Silo, double MadeT, double ComingT, IReadOnlyList<FabLive> Lives)
{
    public int Running => Lives.Count(l => l.Running);
}

public enum ExportState { Soldee, EnRetard, ARisque, Planifiee, Bloquee }

public sealed record ExportOrder(string No, string Client, string Country, string Atelier, double NeedT, double DoneT, DateTime? Due, string? Remark, double RecentTpd)
{
    public double RemainingT => Math.Max(0, NeedT - DoneT);
    public double Percent => NeedT > 0 ? DoneT / NeedT * 100 : 0;

    public ExportState State(DateTime today)
        => RemainingT < 0.05 ? ExportState.Soldee
            : Due is not { } due ? ExportState.Bloquee
            : due.Date < today.Date ? ExportState.EnRetard
            : (due.Date - today.Date).TotalDays <= 10 && RecentTpd * Math.Max(1, (due.Date - today.Date).TotalDays) < RemainingT ? ExportState.ARisque
            : ExportState.Planifiee;
}

public sealed record LocalNeed(FabArticle Article, double NeedT, double DoneT);

public sealed record SiteDay(DateTime Date, int Accidents, int NearMisses, double FiveS, double SemolinaT, double RegrindT, double BlockedT,
    double GasPerT, double KwhPerT, int Present, int Planned, double Preventive, double SemolinaDays, double PackagingDays, int Complaints);

public sealed record MonthForecast(string Atelier, double TargetT, double DoneT, double RemainingT, int DaysLeft, double RequiredTpd, double RecentTpd,
    double LowT, double CentralT, double HighT)
{
    // OK, TENDU, ACCÉLÉRER, HORS DE PORTÉE: required pace / pace of the last 7 days.
    public double Effort => RemainingT <= 0 ? 0 : RecentTpd > 0 ? RequiredTpd / RecentTpd : 99;
    public string Status => RemainingT <= 0 ? "ATTEINT" : Effort > 1.3 ? "HORS DE PORTÉE" : Effort > 1 ? "ACCÉLÉRER" : Effort > 0.9 ? "TENDU" : "OK";
}

public sealed class DemoAction
{
    public int Id { get; init; }
    public DateTime Opened { get; init; }
    public string Origin { get; set; } = "";
    public string Text { get; set; } = "";
    public string Owner { get; set; } = "";
    public DateTime Due { get; set; }
    public bool Done { get; set; }
    public DateTime? DoneAt { get; set; }
    public int Discussed { get; set; }
    public string By { get; init; } = "";
}

public sealed record SheetEntry(double Tonnes, double WasteKg, double Humidity, string Comment, string By, DateTime At, bool Validated);

public sealed partial class FabricationDemo(TimeProvider clock)
{
    private static FabArticle A(string code, string name, string atelier) => new(code, name, atelier);
    private static readonly FabArticle Fin = A("CC-FIN", "Couscous fin", Ateliers.Couscous), Moyen = A("CC-MOY", "Couscous moyen", Ateliers.Couscous),
        Gros = A("CC-GRO", "Couscous gros", Ateliers.Couscous), Mesfouf = A("CC-MES", "Mesfouf", Ateliers.Couscous),
        Penne = A("PC-PEN", "Penne", Ateliers.Courtes), Torsades = A("PC-TOR", "Torsades", Ateliers.Courtes), Coquillettes = A("PC-COQ", "Coquillettes", Ateliers.Courtes),
        Coude = A("PC-COU", "Coude", Ateliers.Courtes), Spaghetti5 = A("PL-SP5", "Spaghetti n°5", Ateliers.Longues), Spaghetti7 = A("PL-SP7", "Spaghetti n°7", Ateliers.Longues),
        Tagliatelle = A("PL-TAG", "Tagliatelle", Ateliers.Longues);

    // CC1, CC2, PC and PL have the targets of the plant's workbook (PC and PL
    // shared between their two machines); CC3 and CC4 are not in it: examples,
    // chosen so that the total stays near what the conditionnement packs.
    public IReadOnlyList<FabLine> Lines { get; } = new[]
    {
        new FabLine("FCC1", "Ligne CC1", Ateliers.Couscous, 4.05, TrsGoal, 12.0, 75, new[] { Moyen, Fin }),
        new FabLine("FCC2", "Ligne CC2", Ateliers.Couscous, 2.7, TrsGoal, 12.0, 50, new[] { Fin, Moyen }),
        new FabLine("FCC3", "Ligne CC3", Ateliers.Couscous, 4.3, TrsGoal, 12.0, 80, new[] { Moyen, Mesfouf }),
        new FabLine("FCC4", "Ligne CC4", Ateliers.Couscous, 4.3, TrsGoal, 12.0, 80, new[] { Gros, Moyen }),
        new FabLine("FPC1", "Machine PC1", Ateliers.Courtes, 2.4, TrsGoal, 12.5, 44, new[] { Penne, Torsades }),
        new FabLine("FPC2", "Machine PC2", Ateliers.Courtes, 2.35, TrsGoal, 12.5, 43, new[] { Coquillettes, Coude }),
        new FabLine("FPL1", "Machine PL1", Ateliers.Longues, 1.45, TrsGoal, 12.5, 27, new[] { Spaghetti5, Spaghetti7 }),
        new FabLine("FPL2", "Machine PL2", Ateliers.Longues, 1.4, TrsGoal, 12.5, 26, new[] { Spaghetti7, Tagliatelle }),
    };

    // The plant's own thresholds: green from 75 %, orange from 60 %.
    public const double TrsGoal = 75, TrsFloor = 60;

    private IReadOnlyList<FabGroup>? _groups;
    public IReadOnlyList<FabGroup> Groups => _groups ??= Lines.GroupBy(l => l.Atelier == Ateliers.Couscous ? l.Id[1..] : l.Id[1..3])
        .Select(g => new FabGroup(g.Key, "Ligne " + g.Key, g.First().Atelier, g.ToList())).ToList();
    public FabGroup Group(string id) => Groups.First(g => g.Id == id);
    public FabGroup GroupOf(string lineId) => Groups.First(g => g.Has(lineId));

    // Chances of a stop and pace of each line: CC3 and PL1 are the weak ones.
    private static readonly Dictionary<string, (double Stops, double Pace)> Character = new()
    {
        ["FCC1"] = (1.0, .852), ["FCC2"] = (0.8, .861), ["FCC3"] = (2.1, .825), ["FCC4"] = (1.2, .839),
        ["FPC1"] = (1.2, .848), ["FPC2"] = (0.9, .857), ["FPL1"] = (2.0, .821), ["FPL2"] = (1.1, .852),
    };

    private readonly object _gate = new();
    private readonly Dictionary<(string, DateTime, int), FabPoste> _done = new();
    private readonly Dictionary<(string, DateTime, int), SheetEntry> _sheets = new();
    private readonly Dictionary<(string, DateTime), string?> _causes = new();
    private List<DemoAction>? _actions;

    public DateTime Now => clock.GetLocalNow().DateTime;
    public DateTime Today => Shifts.ProductionDate(Now);
    public FabLine Line(string id) => Lines.First(l => l.Id == id);

    // Same on every PC and after a restart (string.GetHashCode is not).
    private static Random Rnd(string key)
    {
        var h = 2166136261u;
        foreach (var ch in key)
            h = (h ^ ch) * 16777619u;
        return new Random((int)(h & 0x7FFFFFFF));
    }

    private static double Wave(string key, DateTime at, double hours)
        => Math.Sin(at.Ticks / (double)TimeSpan.TicksPerHour / hours * 2 * Math.PI + Rnd(key).NextDouble() * 6.28);

    // ---------- stops ----------

    // Known: planned, or its cause given when it was declared.
    private sealed record RawStop(DateTime Start, DateTime End, string? Code, string Equipment, string? By, bool Known);

    private List<RawStop> PosteStops(FabLine line, DateTime day, int shift)
    {
        var rnd = Rnd($"{line.Id}{day:yyyyMMdd}{shift}");
        var start = Shifts.Start(day, shift);
        var count = (int)Math.Floor(Character[line.Id].Stops + rnd.NextDouble() * 1.4);
        var causes = FabCauses.For(line.Atelier).ToList();
        var list = new List<RawStop>();
        for (var i = 0; i < count; i++)
        {
            var draw = rnd.Next(causes.Sum(c => c.Weight));
            var cause = causes.First(c => (draw -= c.Weight) < 0);
            var at = start.AddMinutes(10 + 440.0 / count * i + rnd.Next(0, Math.Max(1, 440 / count - 55)));
            list.Add(new RawStop(at, at.AddMinutes(rnd.Next(cause.Min, cause.Max + 1)), cause.Code,
                FabEquipment.OfCause(line.Atelier, cause.Code, at.Minute), null, cause.Family == CauseFamily.Planifie));
        }
        return Declared(line.Id, start, list);
    }

    // Latest first. from / to: production days, both included.
    public IReadOnlyList<FabStop> Stops(DateTime from, DateTime to, string? lineId = null, int? shift = null, string? team = null)
    {
        var now = Now;
        var list = new List<FabStop>();
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
            foreach (var line in Lines.Where(l => lineId == null || l.Id == lineId))
                foreach (var s in Shifts.All.Where(s => shift == null || s == shift))
                {
                    var on = Team(day, s);
                    if (team != null && team != on)
                        continue;
                    foreach (var stop in PosteStops(line, day, s).Where(x => x.Start < now || x.By != null && x.Start == now))
                        list.Add(new FabStop(line.Id, line.Name, stop.Start, stop.End <= now ? stop.End : null, CauseOf(line, stop, now), on, s, day, stop.Equipment, stop.By));
                }
        return list.OrderByDescending(s => s.Start).ToList();
    }

    // Older stops have their cause; the last ones wait for the chef d'équipe.
    private string? CauseOf(FabLine line, RawStop stop, DateTime now)
    {
        lock (_gate)
            if (_causes.TryGetValue((line.Id, stop.Start), out var given))
                return given;
        return stop.Known || stop.End < now.AddHours(-3) ? stop.Code : null;
    }

    // Every change is checked here, whatever the screen shows: the right, held
    // for the team that worked the poste.
    private static void Demand(Actor actor, string permission, string? team = null)
    {
        actor.Demand(permission);
        if (team != null && !actor.AllowsTeam(permission, team))
            throw new AccessDeniedException($"Ce poste est celui de {team} : vous pouvez modifier uniquement les postes de {actor.Team ?? "votre équipe"}.");
    }

    // causeCode null: takes back the cause just given.
    public void Qualify(Actor actor, FabStop stop, string? causeCode)
    {
        Demand(actor, Perm.FabQualifier, Team(stop.ProductionDate, stop.ShiftId));
        if (causeCode != null && FabCauses.For(Line(stop.LineId).Atelier).All(c => c.Code != causeCode))
            throw new RuleViolationException("Cette cause n'existe pas sur cette ligne de fabrication.");
        lock (_gate)
            _causes[(stop.LineId, stop.Start)] = causeCode;
    }

    // ---------- postes ----------

    // The teams of the fabrication: same letters and rotation as the
    // conditionnement, other people.
    public string Team(DateTime day, int shift) => FabTeams.On(day, shift);

    // Another product every three days, not on every line the same day.
    private static FabArticle ArticleOf(FabLine line, DateTime day)
        => line.Articles[((day.Date - new DateTime(2026, 1, 1)).Days + line.Id.Sum(c => c)) / 3 % line.Articles.Count];

    private static string OrderNo(FabLine line, FabArticle article, DateTime day)
        => $"OF-{line.Id[1..]}-{day:yyMM}{line.Articles.ToList().IndexOf(article) + 1:000}";

    // Null: not started yet.
    public FabPoste? Poste(string lineId, DateTime day, int shift)
    {
        var line = Line(lineId);
        var now = Now;
        var start = Shifts.Start(day.Date, shift);
        if (start >= now)
            return null;
        var key = (lineId, day.Date, shift);
        FabPoste? poste;
        lock (_gate)
            _done.TryGetValue(key, out poste);
        if (poste == null)
        {
            var end = start.AddHours(8);
            var until = end < now ? end : now;
            var rnd = Rnd($"P{lineId}{day:yyyyMMdd}{shift}");
            var stops = PosteStops(line, day.Date, shift).Where(s => s.Start < until).Sum(s => ((s.End < until ? s.End : until) - s.Start).TotalMinutes);
            var open = (until - start).TotalMinutes;
            var pace = Character[lineId].Pace + (rnd.NextDouble() - 0.5) * 0.05;
            var tonnes = Math.Max(0, open - stops) / 60 * line.NominalTph * pace;
            var wasteShare = 0.007 + rnd.NextDouble() * 0.007 + (lineId is "FPL1" or "FCC3" ? 0.005 : 0);
            var article = ArticleOf(line, day);
            poste = new FabPoste(line, day.Date, shift, Team(day, shift), article, OrderNo(line, article, day), open, stops, Math.Round(tonnes, 2),
                Math.Round(tonnes * wasteShare * 1000), Math.Round(HumidityAt(line, start.AddMinutes(open / 2)), 1), FabSheetState.EnCours, null);
            if (end < now)
                lock (_gate)
                    _done[key] = poste;
        }
        return WithSheet(poste, now);
    }

    // The sheet: typed for the last ended poste, validated for the older ones.
    private FabPoste WithSheet(FabPoste p, DateTime now)
    {
        SheetEntry? entry;
        lock (_gate)
            _sheets.TryGetValue((p.Line.Id, p.ProductionDate, p.ShiftId), out entry);
        if (entry != null)
            return p with { Tonnes = entry.Tonnes, WasteKg = entry.WasteKg, Humidity = entry.Humidity, Comment = entry.Comment,
                Sheet = entry.Validated ? FabSheetState.Validee : FabSheetState.AValider };
        var ended = p.Start.AddHours(8);
        return p with { Sheet = ended > now ? FabSheetState.EnCours : ended > now.AddHours(-8) ? FabSheetState.ASaisir
            : ended > now.AddHours(-16) ? FabSheetState.AValider : FabSheetState.Validee };
    }

    // Who sent the sheet: somebody else validates it. Null: made up.
    public string? SheetBy(FabPoste p)
    {
        lock (_gate)
            return _sheets.GetValueOrDefault((p.Line.Id, p.ProductionDate, p.ShiftId))?.By;
    }

    public void SaveSheet(Actor actor, string lineId, DateTime day, int shift, double tonnes, double wasteKg, double humidity, string comment, bool validate = false)
    {
        Demand(actor, validate ? Perm.FabValider : Perm.FabSaisir, Team(day, shift));
        var poste = Poste(lineId, day, shift);
        if (poste == null || poste.Sheet == FabSheetState.EnCours)
            throw new RuleViolationException("La fiche est accessible à la fin du poste.");
        if (poste.Sheet == FabSheetState.Validee)
            throw new RuleViolationException("Cette fiche est validée : elle n'est plus modifiable.");
        if (validate && poste.Sheet != FabSheetState.AValider)
            throw new RuleViolationException("Cette fiche n'a pas encore été transmise.");
        if (validate && SheetBy(poste) == actor.Login)
            throw new RuleViolationException("Vous avez transmis cette fiche : elle doit être validée par une autre personne.");
        lock (_gate)
            _sheets[(lineId, day.Date, shift)] = new SheetEntry(tonnes, wasteKg, humidity, comment, validate ? SheetByLocked(lineId, day, shift) ?? actor.Login : actor.Login, Now, validate);
    }

    private string? SheetByLocked(string lineId, DateTime day, int shift) => _sheets.GetValueOrDefault((lineId, day.Date, shift))?.By;

    public IReadOnlyList<FabPoste> Postes(DateTime from, DateTime to, string? lineId = null, string? atelier = null, int? shift = null, string? team = null)
    {
        var list = new List<FabPoste>();
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
            foreach (var line in Lines.Where(l => (lineId == null || l.Id == lineId) && (atelier == null || l.Atelier == atelier)))
                foreach (var s in Shifts.All.Where(s => shift == null || s == shift))
                    if (Poste(line.Id, day, s) is { } p && (team == null || p.Team == team))
                        list.Add(p);
        return list;
    }

    // ---------- people ----------

    private readonly Dictionary<(DateTime, int, string), (FabPresence State, int Late, string By)> _presence = new();
    private readonly HashSet<(DateTime, int, string)> _tasks = new();
    private readonly HashSet<(DateTime, int)> _presenceDone = new();

    // The team of a poste, post by post. Typed on the screen, else made up:
    // the same for everyone.
    public IReadOnlyList<FabAttendance> Attendance(DateTime day, int shift)
    {
        var team = Team(day, shift);
        // Those of the team that rests replace, on the same function.
        var resting = FabTeams.All.First(t => Shifts.All.All(s => Team(day, s) != t));
        var list = new List<FabAttendance>();
        foreach (var person in FabPeople.Of(team))
        {
            var rnd = Rnd($"A{person.Matricule}{day:yyyyMMdd}");
            var draw = rnd.NextDouble();
            var state = draw < .03 ? FabPresence.Absent : draw < .07 ? FabPresence.Conge : draw < .12 ? FabPresence.Retard : FabPresence.Present;
            var late = state == FabPresence.Retard ? 5 * rnd.Next(1, 7) : 0;
            string? by = null;
            lock (_gate)
                if (_presence.TryGetValue((day.Date, shift, person.Matricule), out var typed))
                    (state, late, by) = typed;
            var replacement = state is FabPresence.Absent or FabPresence.Conge
                ? FabPeople.Of(resting).First(p => p.Function == person.Function && p.Atelier == person.Atelier && !list.Any(a => a.Replacement == p))
                : null;
            list.Add(new FabAttendance(person, state, late, replacement, by));
        }
        return list;
    }

    public void SetPresence(Actor actor, DateTime day, int shift, string matricule, FabPresence state)
    {
        var team = Team(day, shift);
        Demand(actor, Perm.FabPointer, team);
        if (Shifts.Start(day, shift) > Now)
            throw new RuleViolationException("Ce poste n'a pas commencé.");
        if (FabPeople.Of(team).All(p => p.Matricule != matricule))
            throw new RuleViolationException($"Cette personne n'appartient pas à {team}.");
        lock (_gate)
        {
            _presence[(day.Date, shift, matricule)] = (state, state == FabPresence.Retard ? 15 : 0, actor.DisplayName);
            _presenceDone.Remove((day.Date, shift));
        }
    }

    // Validated on the screen; the postes that ended were.
    public bool PresenceDone(DateTime day, int shift)
    {
        lock (_gate)
            return _presenceDone.Contains((day.Date, shift)) || Shifts.Start(day, shift).AddHours(8) <= Now;
    }

    public void ValidatePresence(Actor actor, DateTime day, int shift)
    {
        Demand(actor, Perm.FabPointer, Team(day, shift));
        lock (_gate)
            _presenceDone.Add((day.Date, shift));
    }

    // ---------- the poste's tasks ----------

    public bool TaskDone(FabTask task, DateTime day, int shift)
    {
        switch (task.Key)
        {
            case "presence":
                return PresenceDone(day, shift);
            case "causes":
                return Stops(day, day, shift: shift).All(s => s.CauseCode != null);
            case "fiche":
                var team = Team(day, shift);
                return Postes(day.AddDays(-2), day, team: team).All(p => p.Sheet != FabSheetState.ASaisir);
        }
        lock (_gate)
            return _tasks.Contains((day.Date, shift, task.Key));
    }

    public void SetTask(Actor actor, string key, DateTime day, int shift, bool done)
    {
        Demand(actor, Perm.FabSaisir, Team(day, shift));
        lock (_gate)
            _ = done ? _tasks.Add((day.Date, shift, key)) : _tasks.Remove((day.Date, shift, key));
    }

    // The word left for the team that takes over.
    private readonly Dictionary<(DateTime, int), string> _notes = new();

    public string Note(DateTime day, int shift)
    {
        lock (_gate)
            return _notes.GetValueOrDefault((day.Date, shift), "");
    }

    public void SetNote(Actor actor, DateTime day, int shift, string text)
    {
        Demand(actor, Perm.FabSaisir, Team(day, shift));
        lock (_gate)
            _notes[(day.Date, shift)] = text.Trim();
    }

    // ---------- semi-finished silos ----------

    // Between the two shops: what the lines made and the conditionnement has
    // not taken yet. Simulated, as no silo is connected.
    public IReadOnlyList<FabSilo> Silos()
        => Ateliers.All.Select(a =>
        {
            var day = Lines.Where(l => l.Atelier == a).Sum(l => l.DayTargetT);
            var share = Math.Clamp(.55 + .22 * Wave("S" + a, Now, 61) + .08 * Wave("s" + a, Now, 17), .05, .98);
            var capacity = Math.Round(day * 2.5 / 10) * 10;
            return new FabSilo(a, Math.Round(capacity * share, 1), capacity, day);
        }).ToList();

    // ---------- what the conditionnement plans on ----------

    // Net tonnes of the day going on, and what the next 24 hours bring at the
    // present pace: a line at a stop counts for nothing until it runs again.
    public IReadOnlyList<FabSupply> Supply()
    {
        var today = Postes(Today, Today);
        return Silos().Select(s =>
        {
            var lives = Lines.Where(l => l.Atelier == s.Atelier).Select(l => Live(l.Id)).ToList();
            return new FabSupply(s, FabKpi.Of(today.Where(p => p.Line.Atelier == s.Atelier)).NetT, lives.Sum(l => l.RateTph) * 24, lives);
        }).ToList();
    }

    public IReadOnlyList<FabPlan> Plan(int days)
        => Lines.SelectMany(l => Enumerable.Range(0, days).Select(d =>
        {
            var (day, article) = (Today.AddDays(d), ArticleOf(l, Today.AddDays(d)));
            return new FabPlan(l, day, article, l.DayTargetT, article != ArticleOf(l, day.AddDays(-1)));
        })).ToList();

    // ---------- now ----------

    private static double HumidityAt(FabLine line, DateTime at)
        => line.HumidityMax - 0.25 + 0.13 * Wave("H" + line.Id, at, 9) + 0.08 * Wave("h" + line.Id, at, 2.3) + (line.Id is "FPL1" ? 0.16 : line.Id is "FCC3" ? 0.1 : 0);

    private double RateAt(FabLine line, DateTime at)
        => line.NominalTph * (Character[line.Id].Pace + 0.018 * Wave("R" + line.Id, at, 1.7) + 0.012 * Wave("r" + line.Id, at, 0.4));

    public FabLive Live(string lineId)
    {
        var now = Now;
        var (line, day, shift) = (Line(lineId), Today, Shifts.At(now));
        var stops = Stops(day.AddDays(-1), day, lineId);
        var current = stops.FirstOrDefault(s => s.End == null);
        var since = current?.Start ?? stops.FirstOrDefault()?.End ?? Shifts.Start(day, shift);
        return new FabLive(line, current == null, since, current, current == null ? RateAt(line, now) : 0, HumidityAt(line, now), Poste(lineId, day, shift)!);
    }

    // Pace and humidity, one point per step, null when stopped.
    public IReadOnlyList<FabPoint> Series(string lineId, DateTime from, DateTime to, int stepMinutes = 5)
    {
        var line = Line(lineId);
        var stops = Stops(Shifts.ProductionDate(from), Shifts.ProductionDate(to), lineId);
        var list = new List<FabPoint>();
        for (var at = from; at <= to && at <= Now; at = at.AddMinutes(stepMinutes))
        {
            var stopped = stops.Any(s => s.Start <= at && (s.End ?? DateTime.MaxValue) > at);
            list.Add(new FabPoint(at, stopped ? 0 : Math.Round(RateAt(line, at), 3), stopped ? null : Math.Round(HumidityAt(line, at), 2)));
        }
        return list;
    }

    // ---------- Sage: orders, exports, local need ----------

    private DateTime MonthStart => new(Today.Year, Today.Month, 1);
    private int DaysInMonth => DateTime.DaysInMonth(Today.Year, Today.Month);

    // An article's target over the whole month: it does not move with the time of the day.
    private double PlannedT(FabArticle article, FabLine? line = null)
        => Enumerable.Range(0, DaysInMonth).Sum(d => Lines.Where(l => (line == null || l == line) && ArticleOf(l, MonthStart.AddDays(d)) == article).Sum(l => l.DayTargetT));

    public IReadOnlyList<SageOrder> Orders()
    {
        var month = Postes(MonthStart, Today);
        return month.GroupBy(p => p.OrderNo).Select(g =>
        {
            var p = g.First();
            var rnd = Rnd("OF" + g.Key);
            var made = g.Sum(x => x.Tonnes);
            var planned = PlannedT(p.Article, p.Line);
            var export = rnd.NextDouble() < 0.3;
            return new SageOrder(g.Key, p.Article, p.Line.Id, p.Line.Name, export ? "Export" : "Local", export ? $"EXP-{rnd.Next(101, 109)}" : null,
                Math.Ceiling(planned * (0.98 + rnd.NextDouble() * 0.2) / 10) * 10, made, g.Where(x => x.ProductionDate == Today).Sum(x => x.Tonnes),
                MonthStart, MonthStart.AddDays(DaysInMonth - 1));
        }).OrderBy(o => o.LineName).ThenBy(o => o.No).ToList();
    }

    public IReadOnlyList<ExportOrder> Exports()
    {
        var t = Today;
        return new[]
        {
            new ExportOrder("EXP-101", "Client A", "Libye", Ateliers.Couscous, 420, 312, t.AddDays(6), null, 14),
            new ExportOrder("EXP-102", "Client B", "Sénégal", Ateliers.Courtes, 260, 148, t.AddDays(18), null, 9),
            new ExportOrder("EXP-103", "Client C", "Canada", Ateliers.Couscous, 25, 25, t.AddDays(-2), null, 0),
            new ExportOrder("EXP-104", "Client D", "Bénin", Ateliers.Longues, 110, 74, t.AddDays(-1), null, 8),
            new ExportOrder("EXP-105", "Client E", "Égypte", Ateliers.Courtes, 108, 91, t.AddDays(9), null, 6),
            new ExportOrder("EXP-106", "Client F", "Togo", Ateliers.Couscous, 40, 40, t.AddDays(3), null, 0),
            new ExportOrder("EXP-107", "Client A", "Libye", Ateliers.Couscous, 380, 0, t.AddDays(34), null, 0),
            new ExportOrder("EXP-108", "Client G", "Sénégal", Ateliers.Couscous, 200, 60, null, "Suspendue : en attente de paiement", 0),
        };
    }

    public IReadOnlyList<LocalNeed> Needs()
        => Postes(MonthStart, Today).GroupBy(p => p.Article).Select(g =>
        {
            var made = g.Sum(p => p.Tonnes) * 0.8;
            return new LocalNeed(g.Key, Math.Round(PlannedT(g.Key) * 0.8 * (0.92 + Rnd("N" + g.Key.Code).NextDouble() * 0.3) / 5) * 5, made);
        }).OrderByDescending(n => n.NeedT).ToList();

    // By family, or by line of the plant (CC1, CC2... PC, PL).
    public IReadOnlyList<MonthForecast> Forecasts(bool byLine = false)
    {
        var (all, last) = (Postes(MonthStart, Today), Postes(Today.AddDays(-7), Today.AddDays(-1)));
        return (byLine ? Groups.Select(g => (g.Id, g.Machines)) : Ateliers.All.Select(a => (Id: a, Machines: (IReadOnlyList<FabLine>)Lines.Where(l => l.Atelier == a).ToList()))).Select(of =>
        {
            var (atelier, lines) = (of.Id, of.Machines);
            var month = all.Where(p => lines.Contains(p.Line)).ToList();
            var whole = last.Where(p => lines.Contains(p.Line)).ToList();
            var done = month.Sum(p => p.Tonnes);
            var recent = whole.Sum(p => p.Tonnes) / 7;
            var elapsed = Math.Max(0.3, (Now - Shifts.Start(MonthStart, 1)).TotalDays);
            var pace = done / elapsed;
            var target = lines.Sum(l => l.DayTargetT) * DaysInMonth;
            // Whole days after this one, at least the one going on.
            var left = Math.Max(1, DaysInMonth - Today.Day);
            var (low, high) = (Math.Min(recent, pace), Math.Max(recent, pace) * 1.03);
            var remaining = Math.Max(0, target - done);
            return new MonthForecast(atelier, target, done, remaining, left, remaining / left, recent, done + low * left, done + (low + high) / 2 * left, done + high * left);
        }).ToList();
    }

    // ---------- plant day ----------

    public SiteDay Day(DateTime date)
    {
        var rnd = Rnd($"S{date:yyyyMMdd}");
        var made = Postes(date, date).Sum(p => p.Tonnes);
        var crew = Shifts.All.Where(s => Shifts.Start(date, s) < Now).SelectMany(s => Attendance(date, s)).ToList();
        var planned = crew.Count;
        return new SiteDay(date.Date, 0, rnd.NextDouble() < 0.2 ? 1 : 0, 94 + rnd.Next(0, 5), Math.Round(made * (1.009 + rnd.NextDouble() * 0.008), 1),
            Math.Round(made * (0.009 + rnd.NextDouble() * 0.006), 1), rnd.NextDouble() < 0.15 ? 1.2 : 0, Math.Round(46.5 + rnd.NextDouble() * 4.5, 1),
            Math.Round(89 + rnd.NextDouble() * 7, 0), crew.Count(a => a.Working), planned, 85 + rnd.Next(0, 16), Math.Round(4 + rnd.NextDouble() * 4, 1),
            Math.Round(3.5 + rnd.NextDouble() * 5, 1), rnd.Next(0, 3));
    }

    // ---------- actions ----------

    public IReadOnlyList<DemoAction> Actions()
    {
        lock (_gate)
            return Seeded().OrderBy(a => a.Done).ThenBy(a => a.Due).ToList();
    }

    public DemoAction AddAction(Actor actor, string origin, string text, string owner, DateTime due)
    {
        Demand(actor, Perm.PilotageActions);
        lock (_gate)
        {
            var action = new DemoAction { Id = Seeded().Max(a => a.Id) + 1, Opened = Today, Origin = origin, Text = text, Owner = owner, Due = due, By = actor.DisplayName };
            Seeded().Add(action);
            return action;
        }
    }

    public void SetDone(Actor actor, int id, bool done)
    {
        Demand(actor, Perm.PilotageActions);
        lock (_gate)
            if (Seeded().FirstOrDefault(a => a.Id == id) is { } a)
                (a.Done, a.DoneAt) = (done, done ? Now : null);
    }

    public void Discuss(Actor actor, int id)
    {
        Demand(actor, Perm.PilotageActions);
        lock (_gate)
            if (Seeded().FirstOrDefault(a => a.Id == id) is { Done: false } a)
                a.Discussed++;
    }

    private List<DemoAction> Seeded()
    {
        var t = Today;
        return _actions ??= new()
        {
            new() { Id = 1, Opened = t.AddDays(-4), Origin = "Arrêts · Ligne CC3", Text = "Recalibrer le débit d'eau et nettoyer la grille du rouleur", Owner = "Chef de fabrication", Due = t.AddDays(-1), Discussed = 3 },
            new() { Id = 2, Opened = t.AddDays(-2), Origin = "Humidité · Machine PL1", Text = "Contrôler la vanne de régulation vapeur du pré-séchoir", Owner = "Maintenance", Due = t, Discussed = 1 },
            new() { Id = 3, Opened = t.AddDays(-1), Origin = "Commande EXP-104", Text = "Fixer une nouvelle date de livraison avec le client", Owner = "Planning", Due = t.AddDays(1), Discussed = 1 },
            new() { Id = 4, Opened = t.AddDays(-6), Origin = "Déchets · Machine PL1", Text = "Régler la coupe et contrôler la casse en sortie de séchoir", Owner = "Production", Due = t.AddDays(-2), Done = true, DoneAt = t.AddDays(-2), Discussed = 2 },
            new() { Id = 5, Opened = t.AddDays(-3), Origin = "TRS · Ligne PL", Text = "Analyser les arrêts de l'étendeuse et proposer un plan de réduction", Owner = "Chef de fabrication", Due = t.AddDays(2), Discussed = 2 },
            new() { Id = 6, Opened = t.AddDays(-2), Origin = "Énergie · Vapeur", Text = "Vérifier les purgeurs de vapeur des séchoirs CC3 et CC4", Owner = "Maintenance", Due = t.AddDays(3), Discussed = 1 },
            new() { Id = 7, Opened = t.AddDays(-1), Origin = "Qualité · Réclamation", Text = "Transmettre au client le rapport d'analyse du lot de couscous moyen", Owner = "Qualité", Due = t.AddDays(1), Discussed = 1 },
            new() { Id = 8, Opened = t.AddDays(-1), Origin = "Approvisionnement · Emballage", Text = "Confirmer la livraison des films 500 g pour la semaine prochaine", Owner = "Planning", Due = t.AddDays(2), Discussed = 1 },
            new() { Id = 9, Opened = t.AddDays(-8), Origin = "Sécurité · Presqu'accident", Text = "Remplacer le protecteur de la presse PC1 et afficher la consigne", Owner = "Maintenance", Due = t.AddDays(-5), Done = true, DoneAt = t.AddDays(-6), Discussed = 1 },
            new() { Id = 10, Opened = t.AddDays(-7), Origin = "Humidité · Ligne CC3", Text = "Étalonner la sonde d'humidité en sortie de séchoir", Owner = "Qualité", Due = t.AddDays(-3), Done = true, DoneAt = t.AddDays(-3), Discussed = 2 },
            new() { Id = 11, Opened = t.AddDays(-5), Origin = "Effectif · Équipe B", Text = "Former un second conducteur de presse pour les remplacements", Owner = "Production", Due = t.AddDays(-1), Done = true, DoneAt = t.AddDays(-1), Discussed = 1 },
        };
    }
}
