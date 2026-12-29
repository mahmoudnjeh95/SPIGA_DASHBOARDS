using Spiga.Core.Plant;
using Spiga.Core.Security;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Demo;

// A part of a line: a press, a dryer... The usual equipment of each family, an
// example until the plant gives its own list.
public sealed record FabEquipment(string Name, string Picture)
{
    private static readonly Dictionary<string, FabEquipment[]> All = new()
    {
        [Ateliers.Couscous] = new FabEquipment[] { new("Rouleuse", "rouleuse"), new("Cuiseur", "cuiseur"), new("Séchoir", "sechoir"), new("Refroidisseur", "refroid"), new("Tamiseur", "tamis") },
        [Ateliers.Courtes] = new FabEquipment[] { new("Presse", "presse"), new("Trabatto", "trabatto"), new("Préséchoir", "presechoir"), new("Séchoir", "sechoir"), new("Refroidisseur", "refroid") },
        [Ateliers.Longues] = new FabEquipment[] { new("Presse", "presse"), new("Étendeuse", "etendeuse"), new("Préséchoir", "presechoir"), new("Séchoir", "sechoir"), new("Décanneuse", "scie") },
    };

    // In the order of the product.
    public static IReadOnlyList<FabEquipment> Of(string atelier) => All[atelier];

    public string Source => $"_content/Spiga.UI/img/fab/{Picture}.svg";

    // Who holds it on every poste (FabPeople).
    public string Post(string atelier) => Name switch
    {
        "Presse" => "Conducteur presse",
        "Rouleuse" or "Cuiseur" => "Conducteur rouleur-cuiseur",
        "Séchoir" or "Préséchoir" or "Refroidisseur" => "Séchoiriste",
        _ => "Chef de ligne",
    };

    // Where a cause stops the line. pick: any of them, always the same one for the same stop.
    public static string OfCause(string atelier, string code, int pick)
    {
        var all = All[atelier];
        return code switch
        {
            "F_PATE" or "F_MOULE" or "F_PRESSE" or "F_ROULEUR" or "F_SEMOULE" => all[0].Name,
            "F_CUISEUR" or "F_CANNES" => all[1].Name,
            "F_HUMID" or "F_SECHOIR" or "F_UTIL" => "Séchoir",
            "F_COLMAT" or "F_CALIBRE" or "F_SILO" => all[^1].Name,
            _ => all[pick % all.Length].Name,
        };
    }
}

// Attente: the line is stopped by another of its machines.
public enum FabState { Marche, Arret, Planifie, Attente }

public sealed record FabMachine(FabLine Line, FabEquipment Equipment, FabState State, DateTime Since, FabStop? Stop);

public sealed record FabPlannedStop(string LineId, string Equipment, DateTime Start, DateTime End, string CauseCode, string? By);

// What the operators declare on « État des machines ». For now the state is
// typed at the workstation; the day the PLC gives it, only this file changes.
// Kept in memory: a restart of the demonstration forgets it.
public sealed partial class FabricationDemo
{
    private sealed class Declaration
    {
        public required string LineId { get; init; }
        public required string Equipment { get; init; }
        public required DateTime Start { get; init; }
        public required DateTime End { get; set; }
        public string? Code { get; init; }
        public required string By { get; init; }
    }

    private readonly List<Declaration> _declared = new();
    // Simulated stops ended by hand before their time.
    private readonly Dictionary<(string, DateTime), DateTime> _restarted = new();

    // The simulated stops of a poste with what was declared over them: two
    // stops of one line never overlap.
    private List<RawStop> Declared(string lineId, DateTime start, List<RawStop> simulated)
    {
        lock (_gate)
        {
            var own = _declared.Where(d => d.LineId == lineId && d.Start >= start && d.Start < start.AddHours(8) && d.End > d.Start).ToList();
            var list = simulated.Select(s => _restarted.TryGetValue((lineId, s.Start), out var at) ? s with { End = at } : s)
                .Where(s => !own.Any(d => s.Start >= d.Start && s.Start < d.End))
                .Select(s => own.Where(d => d.Start > s.Start && d.Start < s.End).Select(d => d.Start).DefaultIfEmpty(s.End).Min() is var end && end < s.End ? s with { End = end } : s)
                .ToList();
            list.AddRange(own.Select(d => new RawStop(d.Start, d.End, d.Code, d.Equipment, d.By, d.Code != null)));
            return list.OrderBy(s => s.Start).ToList();
        }
    }

    public IReadOnlyList<FabMachine> Machines(FabLive live)
        => FabEquipment.Of(live.Line.Atelier).Select(e => new FabMachine(live.Line, e,
            live.Stop is not { } stop ? FabState.Marche : stop.Equipment != e.Name ? FabState.Attente : stop.Planned ? FabState.Planifie : FabState.Arret,
            live.Since, live.Stop)).ToList();

    // Whether this person may declare on the poste going on.
    public bool MayDeclare(Actor actor) => actor.Can(Perm.FabQualifier) && actor.AllowsTeam(Perm.FabQualifier, Team(Today, Shifts.At(Now)));

    // At the latest the stop ends with its poste: the next team declares its own.
    public void DeclareStop(Actor actor, string lineId, string equipment, string? causeCode)
    {
        var (now, day) = (Now, Today);
        var shift = Shifts.At(now);
        Demand(actor, Perm.FabQualifier, Team(day, shift));
        Check(lineId, equipment, causeCode);
        lock (_gate)
        {
            if (Live(lineId).Stop is { } open)
                throw new RuleViolationException($"{Line(lineId).Name} est déjà à l'arrêt ({open.Equipment}) : remettez-la en marche avant de déclarer un nouvel arrêt.");
            _declared.Add(new Declaration { LineId = lineId, Equipment = equipment, Start = now, End = Shifts.Start(day, shift).AddHours(8), Code = causeCode, By = actor.DisplayName });
        }
    }

    public void Restart(Actor actor, string lineId)
    {
        Demand(actor, Perm.FabQualifier, Team(Today, Shifts.At(Now)));
        lock (_gate)
        {
            if (Live(lineId).Stop is not { } stop)
                throw new RuleViolationException($"{Line(lineId).Name} est déjà en marche.");
            if (_declared.FirstOrDefault(d => d.LineId == lineId && d.Start == stop.Start) is { } mine)
                mine.End = Now;
            else
                _restarted[(lineId, stop.Start)] = Now;
        }
    }

    public void PlanStop(Actor actor, string lineId, string equipment, DateTime start, int minutes, string causeCode)
    {
        var day = Shifts.ProductionDate(start);
        var shift = Shifts.At(start);
        Demand(actor, Perm.FabValider, Team(day, shift));
        Check(lineId, equipment, causeCode);
        if (start <= Now)
            throw new RuleViolationException("La date de l'arrêt planifié doit être postérieure à l'heure actuelle.");
        if (minutes is < 5 or > 480 || start.AddMinutes(minutes) > Shifts.Start(day, shift).AddHours(8))
            throw new RuleViolationException("L'arrêt doit se terminer avant la fin de son poste (06 h, 14 h ou 22 h).");
        lock (_gate)
        {
            if (_declared.Any(d => d.LineId == lineId && d.Start < start.AddMinutes(minutes) && d.End > start))
                throw new RuleViolationException("Un autre arrêt est déjà prévu à cette heure sur cette ligne.");
            _declared.Add(new Declaration { LineId = lineId, Equipment = equipment, Start = start, End = start.AddMinutes(minutes), Code = causeCode, By = actor.DisplayName });
        }
    }

    public void CancelPlanned(Actor actor, FabPlannedStop stop)
    {
        Demand(actor, Perm.FabValider, Team(Shifts.ProductionDate(stop.Start), Shifts.At(stop.Start)));
        lock (_gate)
            _declared.RemoveAll(d => d.LineId == stop.LineId && d.Start == stop.Start && d.Start > Now);
    }

    // The planned stops of the next days: those declared, and the cleanings of the simulation.
    public IReadOnlyList<FabPlannedStop> PlannedStops(string? lineId = null, int days = 5)
    {
        var now = Now;
        return Lines.Where(l => lineId == null || l.Id == lineId)
            .SelectMany(l => Enumerable.Range(0, days).SelectMany(d => Shifts.All.SelectMany(s => PosteStops(l, Today.AddDays(d), s)))
                .Where(s => s.Start > now && s.Code != null && (s.By != null || FabCauses.Find(s.Code)?.Family == CauseFamily.Planifie))
                .Select(s => new FabPlannedStop(l.Id, s.Equipment, s.Start, s.End, s.Code!, s.By)))
            .OrderBy(s => s.Start).ToList();
    }

    private void Check(string lineId, string equipment, string? causeCode)
    {
        var atelier = Line(lineId).Atelier;
        if (FabEquipment.Of(atelier).All(e => e.Name != equipment))
            throw new RuleViolationException("Cette machine n'appartient pas à cette ligne.");
        if (causeCode != null && FabCauses.For(atelier).All(c => c.Code != causeCode))
            throw new RuleViolationException("Cette cause n'existe pas sur cette ligne de fabrication.");
    }
}
