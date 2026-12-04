// DEMO-TEMP: temporary, for the presentation to management; to remove afterwards
// (delete this file and every line marked DEMO-TEMP).
using Spiga.Core.Plant;
using Spiga.Core.Staff;
using Spiga.Core.Waste;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Services;

// What happened to a machine because of who held it (or did not): applied
// to the copy of the real hour buckets of the demo. RunFactor: share of the
// running time kept (0 = stopped all along); SpeedFactor: bags per running
// minute against the usual; QualityLoss: share of the bags in tolerance
// that fall under it. Cause: the stop cause given to the time lost.
public sealed record DemoMachineEffect(
    string MachineId, DateTime From, DateTime To, double RunFactor, double SpeedFactor, double QualityLoss, string Cause, string Comment);

// The pointage of the demo: sheets, permutations, packaging waste and the
// effects on the machines, for every poste of [FromDate, ToDate] ended by Now.
public sealed record DemoPointage(
    IReadOnlyList<AttendanceSheet> Sheets,
    IReadOnlyList<AttendancePermutation> Permutations,
    IReadOnlyList<WasteEntry> Waste,
    IReadOnlyList<DemoMachineEffect> Effects);

// Builds believable pointage sheets for the real employees over months:
// congés, sick spells, accidents du travail, single absences, lateness,
// early departures, overtime, replacements on the same post and on a higher
// one (an ouvrier de manutention on a conducteur's machine, a conducteur on
// a chef d'équipe's ligne), renforts from another team and permutations
// between teams. Each person keeps a profile all along (reliable, often
// late, learning...), so the scores and the verdicts of the page differ
// from one person to the next. Deterministic for a given seed.
public sealed class PolyvalenceDemoGenerator
{
    public const string Author = "demo";

    private enum Archetype
    {
        Pilier,
        Fiable,
        Irregulier,
        Retardataire,
        Apprenti,
    }

    private sealed class Person
    {
        public required Employee Employee { get; init; }
        public required Archetype Kind { get; init; }
        public required double Skill { get; init; }
        public required double Polyvalence { get; init; }
        public required double AbsenceRate { get; init; }
        public required double LateRate { get; init; }
        public Dictionary<DateTime, AbsenceCode> Planned { get; } = new();

        // The machines the person knows: their own and two or three others
        // of the sector, where the chef sends them first.
        public HashSet<string> Known { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Name => Employee.FullName;
    }

    private readonly Random _rng;
    private readonly List<Person> _people;
    private readonly IReadOnlyDictionary<int, ProductionLine> _lines;
    private readonly IPlantReferential _plant;
    private readonly IReadOnlyDictionary<string, string> _sectors;
    private readonly IReadOnlyList<string> _wasteReasons;

    public PolyvalenceDemoGenerator(
        IEnumerable<Employee> employees, IEnumerable<ProductionLine> lines, IPlantReferential plant, IEnumerable<PlantMachine> machines,
        IReadOnlyList<string> wasteReasons, int seed = 2026)
    {
        _rng = new Random(seed);
        _plant = plant;
        _lines = lines.ToDictionary(l => l.Id);
        _sectors = machines.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Sector, StringComparer.OrdinalIgnoreCase);
        _wasteReasons = wasteReasons.Count > 0 ? wasteReasons : new[] { "Réglage machine" };
        _people = employees.Where(e => e.Postings.Count > 0).OrderBy(e => e.Id).Select(NewPerson).ToList();
        var ids = machines.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var p in _people)
        {
            var r = new Random(p.Employee.Id * 31 + 5);
            var own = p.Employee.Postings.Select(x => x.MachineId).LastOrDefault(m => m != null);
            if (own != null)
                p.Known.Add(own);
            var sector = own != null ? _sectors.GetValueOrDefault(own) : null;
            var pool = ids.Where(m => !p.Known.Contains(m) && (sector == null || _sectors[m] == sector)).ToList();
            if (pool.Count < 2)
                pool = ids.Where(m => !p.Known.Contains(m)).ToList();
            foreach (var m in pool.OrderBy(_ => r.Next()).Take(r.Next(2, 4)))
                p.Known.Add(m);
        }
    }

    // The posting of the demo: the one of that day, else the first one (an
    // employee entered last month is shown over the six months).
    public static EmployeePosting PostingOn(Employee e, DateTime date)
        => e.PostingAt(date) ?? e.Postings.OrderBy(p => p.ValidFrom).ThenBy(p => p.Id).First();

    private Person NewPerson(Employee e)
    {
        var r = new Random(e.Id * 7919 + 17);
        var roll = r.NextDouble();
        var kind = roll < 0.2 ? Archetype.Pilier : roll < 0.6 ? Archetype.Fiable : roll < 0.75 ? Archetype.Irregulier
            : roll < 0.85 ? Archetype.Retardataire : Archetype.Apprenti;
        double Between(double a, double b) => a + (b - a) * r.NextDouble();
        return kind switch
        {
            Archetype.Pilier => new Person { Employee = e, Kind = kind, Skill = Between(1.02, 1.07), Polyvalence = Between(0.7, 1), AbsenceRate = 0.004, LateRate = 0.01 },
            Archetype.Fiable => new Person { Employee = e, Kind = kind, Skill = Between(0.94, 1.02), Polyvalence = Between(0.3, 0.7), AbsenceRate = 0.01, LateRate = 0.03 },
            Archetype.Irregulier => new Person { Employee = e, Kind = kind, Skill = Between(0.88, 0.98), Polyvalence = Between(0.2, 0.5), AbsenceRate = 0.045, LateRate = 0.08 },
            Archetype.Retardataire => new Person { Employee = e, Kind = kind, Skill = Between(0.92, 1.0), Polyvalence = Between(0.2, 0.5), AbsenceRate = 0.015, LateRate = 0.2 },
            _ => new Person { Employee = e, Kind = kind, Skill = Between(0.8, 0.9), Polyvalence = Between(0.4, 0.8), AbsenceRate = 0.012, LateRate = 0.04 },
        };
    }

    public DemoPointage Generate(DateTime fromDate, DateTime toDate, DateTime now)
    {
        fromDate = fromDate.Date;
        toDate = toDate.Date;
        PlanSpells(fromDate, toDate);
        var sheets = new List<AttendanceSheet>();
        var permutations = new List<AttendancePermutation>();
        var waste = new List<WasteEntry>();
        var effects = new List<DemoMachineEffect>();
        for (var date = fromDate; date <= toDate; date = date.AddDays(1))
        {
            var day = Day(date, now, effects);
            Permute(date, day, permutations, effects);
            foreach (var s in day)
            {
                sheets.Add(s);
                Waste(s, effects, waste);
            }
        }
        return new DemoPointage(sheets, permutations, waste, effects);
    }

    // ---------- spells planned ahead: congés, maladie, accident du travail ----------

    private void PlanSpells(DateTime from, DateTime to)
    {
        var days = (to - from).Days + 1;
        foreach (var p in _people)
        {
            void Spell(AbsenceCode code, int length)
            {
                if (days <= length)
                    return;
                var start = from.AddDays(_rng.Next(0, days - length));
                for (var i = 0; i < length; i++)
                    p.Planned.TryAdd(start.AddDays(i), code);
            }

            // Congés: one or two weeks over six months.
            for (var i = 0; i < 1 + _rng.Next(0, 2); i++)
                Spell(AbsenceCode.C, _rng.Next(5, 11));
            // Maladie: the irregular ones fall ill more often, for a few days.
            var sick = p.Kind == Archetype.Irregulier ? _rng.Next(2, 5) : _rng.Next(0, 2);
            for (var i = 0; i < sick; i++)
                Spell(AbsenceCode.M, _rng.Next(1, 5));
            // Accident du travail: rare.
            if (_rng.NextDouble() < 0.04)
                Spell(AbsenceCode.AT, _rng.Next(5, 16));
        }
    }

    // ---------- one production day ----------

    private List<AttendanceSheet> Day(DateTime date, DateTime now, List<DemoMachineEffect> effects)
    {
        var sheets = new List<AttendanceSheet>();
        var teamsToday = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A team working two postes the same day is pointed on the first only.
        foreach (var shift in Shifts.All)
        {
            var team = _plant.TeamOnShift(date, shift);
            if (string.IsNullOrEmpty(team) || !teamsToday.Add(team))
                continue;
            var start = Shifts.Start(date, shift);
            if (start.AddHours(8) > now)
                continue;
            sheets.Add(Sheet(date, shift, team, effects));
        }
        // Renforts come from a team resting that day.
        var resting = _people.Where(p => !teamsToday.Contains(PostingOn(p.Employee, date).Team) && Works(p, date)).ToList();
        foreach (var s in sheets)
            Cover(s, resting, effects);
        return sheets;
    }

    private bool Works(Person p, DateTime date) => p.Employee.ActiveOn(date) && !p.Planned.ContainsKey(date.Date);

    private AttendanceSheet Sheet(DateTime date, int shift, string team, List<DemoMachineEffect> effects)
    {
        var start = Shifts.Start(date, shift);
        var end = start.AddHours(8);
        var chef = "";
        var sheet = new AttendanceSheet
        {
            ProductionDate = date, ShiftId = shift, Team = team, Status = SheetStatus.Validee, Version = 1,
            CreatedBy = Author, CreatedAt = start, ValidatedAt = end.AddMinutes(-15),
        };
        foreach (var p in _people.Where(p => p.Employee.ActiveOn(date) && Same(PostingOn(p.Employee, date).Team, team)))
        {
            var posting = PostingOn(p.Employee, date);
            var line = new AttendanceLine
            {
                EmployeeId = p.Employee.Id, FullName = p.Name, Function = posting.Function, HomeTeam = posting.Team,
                MachineId = posting.MachineId, LineId = posting.LineId,
            };
            if (posting.Function == StaffFunction.ChefConditionnement)
                chef = p.Name;
            if (p.Planned.TryGetValue(date, out var planned))
            {
                line.Status = LineStatus.Absent;
                line.Absence = planned;
            }
            else if (_rng.NextDouble() < p.AbsenceRate)
            {
                line.Status = LineStatus.Absent;
                line.Absence = AbsenceCode.A;
            }
            else
            {
                line.Status = LineStatus.Present;
                line.EntryAt = start;
                line.ExitAt = end;
                if (_rng.NextDouble() < p.LateRate)
                {
                    line.EntryAt = start.AddMinutes(Pick(5, 10, 10, 15, 15, 20, 30, 45, 60));
                    Stop(line, start, line.EntryAt.Value, "OPERATEUR", $"Retard de {p.Name}", effects);
                }
                var roll = _rng.NextDouble();
                if (roll < 0.012 + (p.Kind == Archetype.Irregulier ? 0.02 : 0))
                {
                    line.ExitAt = end.AddMinutes(-Pick(30, 60, 90, 120));
                    Stop(line, line.ExitAt.Value, end, "OPERATEUR", $"Départ anticipé de {p.Name}", effects);
                }
                else if (roll > 0.95 && StaffFunctions.Rank(posting.Function) >= 1)
                    line.ExitAt = end.AddMinutes(Pick(60, 60, 120));
            }
            sheet.Lines.Add(line);
        }
        sheet.ValidatedBy = sheet.UpdatedBy = string.IsNullOrEmpty(chef) ? Author : chef;
        return sheet;
    }

    // A machine holder late or gone early with no one on the machine: it
    // stands still meanwhile.
    private void Stop(AttendanceLine line, DateTime from, DateTime to, string cause, string comment, List<DemoMachineEffect> effects)
    {
        if (to <= from || !StaffFunctions.HoldsMachine(line.Function) || line.MachineId == null)
            return;
        var factor = line.Function == StaffFunction.Conducteur ? 0 : 0.6;
        effects.Add(new DemoMachineEffect(line.MachineId, from, to, factor, 1, 0, cause, comment));
    }

    // ---------- replacements ----------

    // Who may take over the post of an absent person, best first: an
    // ouvrier for a conducteur (step up), a conducteur for a chef d'équipe,
    // the same function on another machine, an ouvrier de nettoyage or de
    // mise en carton for an ouvrier de manutention.
    private static int Fit(StaffFunction absent, StaffFunction candidate) => (absent, candidate) switch
    {
        (StaffFunction.ChefLigne, StaffFunction.Conducteur) => 3,
        (StaffFunction.Conducteur, StaffFunction.Emballage) => 3,
        (StaffFunction.Conducteur, StaffFunction.Conducteur) => 1,
        (StaffFunction.Emballage, StaffFunction.Emballage) => 2,
        (StaffFunction.Emballage, StaffFunction.MiseEnCarton) => 2,
        (StaffFunction.Emballage, StaffFunction.Nettoyage) => 1,
        _ => 0,
    };

    private void Cover(AttendanceSheet sheet, List<Person> resting, List<DemoMachineEffect> effects)
    {
        var start = sheet.Start;
        var end = sheet.End;
        var byId = _people.ToDictionary(p => p.Employee.Id);
        foreach (var absent in sheet.Lines.Where(l => l.Status == LineStatus.Absent).ToList())
        {
            var holdsPost = StaffFunctions.HoldsMachine(absent.Function) && absent.MachineId != null
                            || StaffFunctions.HoldsLine(absent.Function) && absent.LineId != null;
            if (!holdsPost)
                continue;
            var chance = absent.Function == StaffFunction.Conducteur ? 0.85 : absent.Function == StaffFunction.ChefLigne ? 0.8 : 0.6;
            AttendanceLine? by = null;
            Person? who = null;
            if (_rng.NextDouble() < chance)
            {
                var candidates = sheet.Lines
                    .Where(l => l.Status == LineStatus.Present && !l.IsActing && l.EntryAt == start && Fit(absent.Function, l.Function) > 0
                                && !sheet.Lines.Any(o => o.ReplacesEmployeeId == l.EmployeeId))
                    .Select(l => (Line: l, Person: byId[l.EmployeeId]))
                    .OrderByDescending(c => Fit(absent.Function, c.Line.Function) + c.Person.Polyvalence * 2 + _rng.NextDouble()
                                             // The ouvrier of the same machine knows it best.
                                             + (absent.MachineId != null && string.Equals(c.Line.MachineId, absent.MachineId, StringComparison.OrdinalIgnoreCase) ? 2 : 0)
                                             + (absent.MachineId != null && c.Person.Known.Contains(absent.MachineId) ? 2.5 : 0))
                    .ToList();
                // One time in five a renfort from a resting team comes instead.
                if (candidates.Count == 0 || _rng.NextDouble() < 0.2)
                {
                    var renfort = resting
                        .Where(p => Fit(absent.Function, PostingOn(p.Employee, sheet.ProductionDate).Function) > 0)
                        .OrderByDescending(p => p.Polyvalence + _rng.NextDouble() + (absent.MachineId != null && p.Known.Contains(absent.MachineId) ? 1.5 : 0))
                        .FirstOrDefault();
                    if (renfort != null)
                    {
                        resting.Remove(renfort);
                        var posting = PostingOn(renfort.Employee, sheet.ProductionDate);
                        by = new AttendanceLine
                        {
                            EmployeeId = renfort.Employee.Id, FullName = renfort.Name, Function = posting.Function, HomeTeam = posting.Team,
                            IsRenfort = true, Status = LineStatus.Present, EntryAt = start, ExitAt = end,
                        };
                        sheet.Lines.Add(by);
                        who = renfort;
                    }
                }
                if (by == null && candidates.Count > 0)
                    (by, who) = candidates[0];
            }
            if (by == null || who == null)
            {
                // No one: the post stays empty all the poste.
                if (absent.MachineId != null)
                    effects.Add(new DemoMachineEffect(absent.MachineId, start, end, absent.Function == StaffFunction.Conducteur ? 0.15 : 0.8, 1, 0,
                        "OPERATEUR", $"Poste de {absent.FullName} non remplacé"));
                else if (absent.LineId is { } lid && _lines.TryGetValue(lid, out var l))
                    foreach (var m in l.Machines)
                        effects.Add(new DemoMachineEffect(m, start, end, 0.93, 1, 0, "REGLAGE", $"Ligne sans chef d'équipe ({absent.FullName} absent)"));
                continue;
            }
            var from = by.IsRenfort ? start : start.AddMinutes(_rng.NextDouble() < 0.7 ? 0 : Pick(30, 60, 90));
            by.ReplacesEmployeeId = absent.EmployeeId;
            by.ActingFunction = absent.Function;
            by.ActingMachineId = absent.MachineId;
            by.ActingLineId = absent.LineId;
            by.ActingFrom = from;
            if (from > start && absent.MachineId != null)
                effects.Add(new DemoMachineEffect(absent.MachineId, start, from, 0.1, 1, 0, "OPERATEUR", $"En attente d'un remplaçant pour {absent.FullName}"));
            // The machine under the replacement: better or worse than usual
            // by the person's skill; a first time on a higher post costs more.
            var stepUp = StaffFunctions.Rank(absent.Function) > StaffFunctions.Rank(by.Function);
            var skill = who.Skill - (stepUp && who.Kind == Archetype.Apprenti ? 0.04 : 0);
            var machines = absent.MachineId != null ? new[] { absent.MachineId }
                : absent.LineId is { } lineId && _lines.TryGetValue(lineId, out var line) ? line.Machines.ToArray() : Array.Empty<string>();
            var weight = absent.LineId != null ? 0.5 : 1;
            foreach (var m in machines)
            {
                var run = skill >= 1 ? 1.0 : Math.Max(0.55, 1 - (1 - skill) * 1.6 * weight);
                var speed = 1 + (skill - 1) * 0.6 * weight;
                var quality = skill >= 0.95 ? 0 : (0.95 - skill) * 0.15 * weight;
                var cause = skill >= 0.97 ? "MICRO" : Pick("REGLAGE", "REGLAGE", "MICRO", "FORMAT", "QUALITE");
                effects.Add(new DemoMachineEffect(m, from, by.ExitAt ?? end, run, speed, quality, cause,
                    $"{who.Name} remplace {absent.FullName}" + (stepUp ? " (poste supérieur)" : "")));
            }
        }
    }

    // ---------- permutations between teams ----------

    // A few days, two people of the same function in two teams working that
    // day swap their postes (or, now and then, an ouvrier swaps with a
    // conducteur: another post). Each is "ailleurs" on his own sheet and a
    // renfort on the other one.
    private void Permute(DateTime date, List<AttendanceSheet> day, List<AttendancePermutation> permutations, List<DemoMachineEffect> effects)
    {
        if (day.Count < 2 || _rng.NextDouble() > 0.12)
            return;
        var a = day[_rng.Next(day.Count)];
        var b = day.Where(s => s != a).ElementAt(_rng.Next(day.Count - 1));
        static bool Free(AttendanceSheet s, AttendanceLine l)
            => l.Status == LineStatus.Present && !l.IsRenfort && !l.IsActing && l.EntryAt == s.Start && l.ExitAt == s.End
               && !s.Lines.Any(o => o.ReplacesEmployeeId == l.EmployeeId) && l.Function != StaffFunction.ChefConditionnement;
        var sameFunction = _rng.NextDouble() < 0.75;
        var pairs = (from la in a.Lines.Where(l => Free(a, l))
                     from lb in b.Lines.Where(l => Free(b, l))
                     where sameFunction ? la.Function == lb.Function
                         : la.Function == StaffFunction.Emballage && lb.Function == StaffFunction.Conducteur
                     select (la, lb)).ToList();
        if (pairs.Count == 0)
            return;
        var (lineA, lineB) = pairs[_rng.Next(pairs.Count)];
        void Swap(AttendanceSheet own, AttendanceLine leaving, AttendanceSheet other, AttendanceLine replaced)
        {
            other.Lines.Add(new AttendanceLine
            {
                EmployeeId = leaving.EmployeeId, FullName = leaving.FullName, Function = leaving.Function, HomeTeam = leaving.HomeTeam,
                IsRenfort = true, Status = LineStatus.Present, EntryAt = other.Start, ExitAt = other.End,
                MachineId = replaced.MachineId, LineId = replaced.LineId,
                ReplacesEmployeeId = leaving.Function == replaced.Function ? null : replaced.EmployeeId,
                ActingFunction = leaving.Function == replaced.Function ? null : replaced.Function,
                ActingMachineId = leaving.Function == replaced.Function ? null : replaced.MachineId,
                ActingLineId = leaving.Function == replaced.Function ? null : replaced.LineId,
                ActingFrom = leaving.Function == replaced.Function ? null : other.Start,
            });
            leaving.Status = LineStatus.Ailleurs;
            leaving.EntryAt = leaving.ExitAt = null;
            if (leaving.Function != replaced.Function && replaced.MachineId != null)
            {
                var person = _people.First(p => p.Employee.Id == leaving.EmployeeId);
                effects.Add(new DemoMachineEffect(replaced.MachineId, other.Start, other.End, Math.Min(1, 0.6 + 0.4 * person.Skill),
                    1 + (person.Skill - 1) * 0.5, 0.004, "REGLAGE", $"Permutation : {leaving.FullName} sur le poste de {replaced.FullName}"));
            }
        }
        Swap(a, lineA, b, lineB);
        Swap(b, lineB, a, lineA);
        permutations.Add(new AttendancePermutation
        {
            ProductionDate = date,
            EmployeeA = lineA.EmployeeId, NameA = lineA.FullName, TeamA = a.Team, ShiftA = a.ShiftId,
            EmployeeB = lineB.EmployeeId, NameB = lineB.FullName, TeamB = b.Team, ShiftB = b.ShiftId,
            CreatedBy = Author, CreatedAt = date.AddHours(-12),
        });
    }

    // ---------- packaging waste ----------

    // Film and cartons thrown on the machines held that poste: more under a
    // weak replacement, less under a strong one.
    private void Waste(AttendanceSheet sheet, IReadOnlyList<DemoMachineEffect> effects, List<WasteEntry> waste)
    {
        var machines = sheet.Lines
            .Where(l => l.Status == LineStatus.Present)
            .SelectMany(l => new[] { l.MachineId, l.ActingMachineId })
            .Where(m => m != null && _sectors.ContainsKey(m))
            .Select(m => m!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var m in machines)
        {
            if (_rng.NextDouble() > 0.55)
                continue;
            var during = effects.Where(e => Same(e.MachineId, m) && e.From < sheet.End && e.To > sheet.Start).ToList();
            var factor = during.Count == 0 ? 1 : during.Max(e => 1 + Math.Max(0, 1 - e.RunFactor) * 1.5 + e.QualityLoss * 20 - Math.Max(0, e.SpeedFactor - 1) * 4);
            var kg = Math.Round(Math.Max(0.2, (1.5 + _rng.NextDouble() * 4) * factor), 1);
            waste.Add(new WasteEntry
            {
                Kind = WasteKind.Emballage, ProductionDate = sheet.ProductionDate, ShiftId = sheet.ShiftId, Team = sheet.Team,
                Sector = _sectors[m], MachineId = m, Quantity = kg, Unit = WasteUnits.Kg,
                Reason = factor > 1.3 ? _wasteReasons[0] : _wasteReasons[_rng.Next(_wasteReasons.Count)],
                Status = WasteStatus.Validee, CreatedBy = Author, CreatedAt = sheet.End.AddMinutes(-20),
                ValidatedBy = sheet.ValidatedBy, ValidatedAt = sheet.End,
            });
        }
    }

    private T Pick<T>(params T[] values) => values[_rng.Next(values.Length)];

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

// The machines' side of the demo: a copy of the real hour buckets and stop
// causes, repeated back in time when the real history is shorter than the
// demo, then changed by the effects of the pointage.
public static class DemoMachines
{
    // Real days [realFrom, realTo) repeated back over [demoFrom, realFrom)
    // by whole weeks: a Monday morning stays a Monday morning.
    public static List<ProductionBucket> Tile(IReadOnlyList<ProductionBucket> real, DateTime demoFrom, DateTime realFrom, DateTime realTo)
    {
        var list = real.Select(Clone).ToList();
        var weeks = (int)Math.Floor((realTo - realFrom).TotalDays / 7);
        if (weeks < 1)
            return list;
        var period = TimeSpan.FromDays(7 * weeks);
        var source = real.Where(b => b.StartTime >= realFrom && b.StartTime < realFrom + period).ToList();
        for (var k = 1; realFrom - k * period + period > demoFrom; k++)
            foreach (var b in source)
            {
                var start = b.StartTime - k * period;
                if (start < demoFrom || start >= realFrom)
                    continue;
                var copy = Clone(b);
                copy.StartTime = start;
                copy.EndTime = b.EndTime - k * period;
                list.Add(copy);
            }
        return list;
    }

    public static List<StopQualification> Tile(IReadOnlyList<StopQualification> real, DateTime demoFrom, DateTime realFrom, DateTime realTo)
    {
        var list = real.Select(q => Shifted(q, TimeSpan.Zero)).ToList();
        var weeks = (int)Math.Floor((realTo - realFrom).TotalDays / 7);
        if (weeks < 1)
            return list;
        var period = TimeSpan.FromDays(7 * weeks);
        var source = real.Where(q => q.StopStart >= realFrom && q.StopStart < realFrom + period).ToList();
        for (var k = 1; realFrom - k * period + period > demoFrom; k++)
            foreach (var q in source)
            {
                var start = q.StopStart - k * period;
                if (start >= demoFrom && start < realFrom)
                    list.Add(Shifted(q, -(k * period)));
            }
        return list;
    }

    private static StopQualification Shifted(StopQualification q, TimeSpan by) => new()
    {
        MachineId = q.MachineId, StopStart = q.StopStart + by, StopEnd = q.StopEnd + by, ShiftDate = q.ShiftDate + by, ShiftId = q.ShiftId,
        Team = q.Team, CauseCode = q.CauseCode, Component = q.Component, Comment = q.Comment, IsManual = q.IsManual, CreatedAt = q.CreatedAt + by,
    };

    public static ProductionBucket Clone(ProductionBucket b)
    {
        var copy = new ProductionBucket
        {
            MachineId = b.MachineId, ProductionId = b.ProductionId, ProductCode = b.ProductCode, ProductName = b.ProductName,
            TargetNetWeight = b.TargetNetWeight, ShiftId = b.ShiftId, StartTime = b.StartTime, EndTime = b.EndTime,
            TotalBags = b.TotalBags, BagsUnderTolerance = b.BagsUnderTolerance, BagsInTolerance = b.BagsInTolerance,
            BagsOverTolerance = b.BagsOverTolerance, BagsIndeterminate = b.BagsIndeterminate, MetalRejects = b.MetalRejects,
            ObservedMinutes = b.ObservedMinutes, RunMinutes = b.RunMinutes, PlannedStopMinutes = b.PlannedStopMinutes,
            MaxSpeedBagsPerMinute = b.MaxSpeedBagsPerMinute, SteadyBags = b.SteadyBags, SteadyMinutes = b.SteadyMinutes,
            IdealMinutes = b.IdealMinutes, RatedRunMinutes = b.RatedRunMinutes, NominalRate = b.NominalRate,
        };
        copy.WeightParts.AddRange(b.WeightParts);
        return copy;
    }

    // Hour buckets when the production database has no usable history:
    // every machine running on the postes a team works, 80-95 % of the time.
    public static List<ProductionBucket> Synthetic(IEnumerable<PlantMachine> machines, IPlantReferential plant, DateTime from, DateTime to, int seed = 7)
    {
        var rng = new Random(seed);
        var list = new List<ProductionBucket>();
        foreach (var m in machines)
        {
            var rate = 30 + rng.Next(0, 31);
            var target = new[] { 250.0, 500, 1000, 5000 }[rng.Next(4)];
            for (var t = from.Date.AddHours(6); t < to; t = t.AddHours(1))
            {
                var shift = Shifts.At(t);
                if (string.IsNullOrEmpty(plant.TeamOnShift(Shifts.ProductionDate(t), shift)))
                    continue;
                var run = 60 * (0.8 + rng.NextDouble() * 0.15);
                var bags = (long)(rate * run * (0.85 + rng.NextDouble() * 0.12));
                var under = (long)(bags * 0.02 * rng.NextDouble());
                var over = (long)(bags * 0.015 * rng.NextDouble());
                var b = new ProductionBucket
                {
                    MachineId = m.Id, ProductionId = $"DEMO-{m.Id}", ProductCode = $"P{target:0}", ProductName = $"Produit {target:0} g",
                    TargetNetWeight = target, ShiftId = shift, StartTime = t, EndTime = t.AddHours(1),
                    TotalBags = bags, BagsUnderTolerance = under, BagsOverTolerance = over, BagsInTolerance = bags - under - over,
                    ObservedMinutes = 60, RunMinutes = run, MaxSpeedBagsPerMinute = rate * 1.05,
                    SteadyBags = bags, SteadyMinutes = run, NominalRate = rate, IdealMinutes = bags / (double)rate, RatedRunMinutes = run,
                };
                b.WeightParts.Add(new WeightPart(b.ProductionId, target, bags, bags * target * (1 + (rng.NextDouble() - 0.3) * 0.01)));
                list.Add(b);
            }
        }
        return list;
    }

    // Applies the effects to the buckets (in place) and returns the stop
    // causes of the time they lost.
    public static List<StopQualification> Apply(List<ProductionBucket> buckets, IEnumerable<DemoMachineEffect> effects, IPlantReferential plant)
    {
        var qualifications = new List<StopQualification>();
        var byMachine = buckets.ToLookup(b => b.MachineId, StringComparer.OrdinalIgnoreCase);
        foreach (var e in effects)
        {
            var lost = 0.0;
            foreach (var b in byMachine[e.MachineId])
            {
                var from = b.StartTime > e.From ? b.StartTime : e.From;
                var to = b.EndTime < e.To ? b.EndTime : e.To;
                var length = (b.EndTime - b.StartTime).TotalMinutes;
                if (to <= from || length <= 0 || b.RunMinutes <= 0)
                    continue;
                var share = (to - from).TotalMinutes / length;
                var keep = 1 - share * (1 - e.RunFactor);
                var speed = 1 + share * (e.SpeedFactor - 1);
                lost += b.RunMinutes * (1 - keep);
                Scale(b, keep, speed, share * e.QualityLoss);
            }
            if (lost < 1)
                continue;
            var date = Shifts.ProductionDate(e.From);
            var shift = Shifts.At(e.From);
            qualifications.Add(new StopQualification
            {
                MachineId = e.MachineId, StopStart = e.From, StopEnd = e.From.AddMinutes(Math.Min(lost, (e.To - e.From).TotalMinutes)),
                ShiftDate = date, ShiftId = shift, Team = plant.TeamOnShift(date, shift), CauseCode = e.Cause, Comment = e.Comment,
                IsManual = true, CreatedAt = e.To,
            });
        }
        return qualifications;
    }

    private static void Scale(ProductionBucket b, double keep, double speed, double qualityLoss)
    {
        var bags = keep * speed;
        long S(long n) => (long)Math.Round(n * bags);
        b.RunMinutes *= keep;
        b.RatedRunMinutes *= keep;
        b.SteadyMinutes *= keep;
        b.IdealMinutes *= bags;
        // Never faster than the nominal rate.
        if (b.RatedRunMinutes > 0 && b.IdealMinutes > b.RatedRunMinutes)
            b.IdealMinutes = b.RatedRunMinutes;
        var ratio = b.TotalBags > 0 && b.NominalRate > 0 ? b.IdealMinutes * b.NominalRate / b.TotalBags : bags;
        long R(long n) => b.NominalRate > 0 ? (long)Math.Round(n * ratio) : S(n);
        b.TotalBags = R(b.TotalBags);
        b.BagsUnderTolerance = R(b.BagsUnderTolerance);
        b.BagsOverTolerance = R(b.BagsOverTolerance);
        b.BagsIndeterminate = R(b.BagsIndeterminate);
        b.BagsInTolerance = Math.Max(0, b.TotalBags - b.BagsUnderTolerance - b.BagsOverTolerance - b.BagsIndeterminate);
        b.SteadyBags = R(b.SteadyBags);
        b.MetalRejects = R(b.MetalRejects);
        b.MaxSpeedBagsPerMinute *= speed;
        if (qualityLoss > 0)
        {
            var moved = (long)Math.Round(b.BagsInTolerance * qualityLoss);
            b.BagsInTolerance -= moved;
            b.BagsUnderTolerance += moved;
        }
        if (b.TotalBags == 0)
            b.SteadyMinutes = 0;
        var parts = b.WeightParts.Select(p => p with
        {
            Bags = (long)Math.Round(p.Bags * (b.NominalRate > 0 ? ratio : bags)),
            WeightSum = p.WeightSum * (b.NominalRate > 0 ? ratio : bags),
        }).ToList();
        b.WeightParts.Clear();
        b.WeightParts.AddRange(parts);
    }
}
