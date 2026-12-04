// DEMO-TEMP: tests of the demonstration data of Polyvalence et performance;
// to remove with it after the presentation.
using Spiga.Core.Plant;
using Spiga.Core.Staff;
using Spiga.Core.Waste;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using Xunit;

namespace Spiga.Tests;

public class PolyvalenceDemoTests
{
    // Three teams in rotation, one resting each day (renforts come from it).
    private sealed class RotationPlant : IPlantReferential
    {
        public Task<IReadOnlyList<PlantMachine>> GetMachinesAsync() => Task.FromResult<IReadOnlyList<PlantMachine>>(Machines);
        public IReadOnlyList<string> Teams { get; } = new[] { "A", "B", "C", "D" };

        public string TeamOnShift(DateTime date, int shift) => Teams[(date.DayOfYear + shift) % 4];
    }

    private static readonly PlantMachine[] Machines =
        Enumerable.Range(1, 6).Select(i => new PlantMachine($"PC0{i}", $"Peseuse PC0{i}", Sectors.PateCourte)).ToArray();

    // Per team: a chef de conditionnement, a chef d'équipe on the ligne, six
    // conducteurs and six ouvriers on the six machines, two nettoyage, one
    // mise en carton. One posting entered last month (the demo goes back
    // before it anyway).
    private static List<Employee> Staff()
    {
        var list = new List<Employee>();
        var id = 1;
        foreach (var team in new[] { "A", "B", "C", "D" })
        {
            void Add(StaffFunction f, string? machine = null, int? line = null) => list.Add(new Employee
            {
                Id = id, FullName = $"Employé {id++}", Postings =
                {
                    new EmployeePosting { Id = id, ValidFrom = new DateTime(2026, 11, 1), Team = team, Function = f, MachineId = machine, LineId = line },
                },
            });
            Add(StaffFunction.ChefConditionnement);
            Add(StaffFunction.ChefLigne, line: 1);
            foreach (var m in Machines)
            {
                Add(StaffFunction.Conducteur, m.Id);
                Add(StaffFunction.Emballage, m.Id);
            }
            Add(StaffFunction.Nettoyage);
            Add(StaffFunction.Nettoyage);
            Add(StaffFunction.MiseEnCarton);
        }
        return list;
    }

    private static readonly ProductionLine[] Lines = { new() { Id = 1, Name = "Pâte courte", Machines = Machines.Select(m => m.Id).ToList() } };

    // Clicked on 04/12/2026 at 15:10: the night and morning postes of the
    // day are ended, the afternoon one is not.
    private static readonly DateTime Now = new(2026, 12, 4, 15, 10, 0);
    private static readonly DateTime To = Shifts.ProductionDate(Now);
    private static readonly DateTime From = To.AddMonths(-6).AddDays(1);

    private static DemoPointage Generate(int seed = 2026)
        => new PolyvalenceDemoGenerator(Staff(), Lines, new RotationPlant(), Machines, new[] { "Réglage machine", "Film défectueux" }, seed)
            .Generate(From, To, Now);

    [Fact]
    public void Covers_six_months_up_to_the_last_poste_ended_when_imported()
    {
        var p = Generate();
        Assert.Equal(From, p.Sheets.Min(s => s.ProductionDate));
        Assert.Equal(To, p.Sheets.Max(s => s.ProductionDate));
        Assert.All(p.Sheets, s => Assert.True(s.End <= Now));
        // Today's morning poste is there, the afternoon one (not ended) is not.
        Assert.Contains(p.Sheets, s => s.ProductionDate == To && s.ShiftId == 1);
        Assert.DoesNotContain(p.Sheets, s => s.ProductionDate == To && s.ShiftId == 2);
        Assert.All(p.Sheets, s => Assert.Equal(SheetStatus.Validee, s.Status));
        // Every employee is on the sheets from the first weeks on.
        Assert.Equal(Staff().Count, p.Sheets.Where(s => s.ProductionDate < From.AddDays(14)).SelectMany(s => s.Lines).Select(l => l.EmployeeId).Distinct().Count());
    }

    [Fact]
    public void Holds_every_case_the_page_reads()
    {
        var p = Generate();
        var lines = p.Sheets.SelectMany(s => s.Lines.Select(l => (s, l))).ToList();
        foreach (var code in AbsenceCodes.All)
            Assert.Contains(lines, x => x.l.Status == LineStatus.Absent && x.l.Absence == code);
        Assert.Contains(lines, x => x.l.EntryAt > x.s.Start);                     // retards
        Assert.Contains(lines, x => x.l.ExitAt < x.s.End && x.l.Status == LineStatus.Present); // départs anticipés
        Assert.Contains(lines, x => x.l.ExitAt > x.s.End);                         // heures supplémentaires
        Assert.Contains(lines, x => x.l.IsStepUp);                                 // poste supérieur
        Assert.Contains(lines, x => x.l.IsActing && x.l.ActingFunction == x.l.Function); // même poste, autre machine
        Assert.Contains(lines, x => x.l.IsActing && x.l.ActingFunction == StaffFunction.ChefLigne); // conducteur sur la ligne
        Assert.Contains(lines, x => x.l.IsRenfort && x.l.IsActing);                // renfort d'une autre équipe
        Assert.Contains(lines, x => x.l.Status == LineStatus.Ailleurs);            // permutation
        Assert.NotEmpty(p.Permutations);
        Assert.NotEmpty(p.Waste);
        Assert.All(p.Waste, w => Assert.Equal(WasteKind.Emballage, w.Kind));
        // Stops that cost production: machines left alone, weak replacements.
        Assert.Contains(p.Effects, e => e.Cause == "OPERATEUR" && e.RunFactor < 0.5);
        Assert.Contains(p.Effects, e => e.Cause != "OPERATEUR" && e.SpeedFactor < 1);
        // Nobody holds two posts at once, nobody is replaced twice.
        foreach (var s in p.Sheets)
        {
            Assert.Equal(s.Lines.Count, s.Lines.Select(l => l.EmployeeId).Distinct().Count());
            var replaced = s.Lines.Where(l => l.ReplacesEmployeeId != null && !l.IsRenfort || l.IsRenfort && l.ActingFrom == s.Start && l.ReplacesEmployeeId != null)
                .Select(l => l.ReplacesEmployeeId).ToList();
            Assert.Equal(replaced.Count, replaced.Distinct().Count());
        }
    }

    [Fact]
    public void The_same_seed_gives_the_same_demo()
    {
        var a = Generate();
        var b = Generate();
        Assert.Equal(a.Sheets.Count, b.Sheets.Count);
        Assert.Equal(a.Sheets.Sum(s => s.Lines.Count(l => l.IsActing)), b.Sheets.Sum(s => s.Lines.Count(l => l.IsActing)));
        Assert.Equal(a.Waste.Sum(w => w.Quantity), b.Waste.Sum(w => w.Quantity));
    }

    [Fact]
    public void Real_weeks_are_repeated_back_by_whole_weeks()
    {
        var realFrom = new DateTime(2026, 10, 20, 6, 0, 0); // a Tuesday
        var hours = Enumerable.Range(0, 24 * 45).Select(h => new ProductionBucket
        {
            MachineId = "PC01", StartTime = realFrom.AddHours(h), EndTime = realFrom.AddHours(h + 1), ShiftId = Shifts.At(realFrom.AddHours(h)),
            TotalBags = 100 + h, ObservedMinutes = 60, RunMinutes = 50,
        }).ToList();
        var demoFrom = Shifts.Start(From, 1);
        var tiled = DemoMachines.Tile(hours, demoFrom, realFrom, Now);
        // One bucket per hour from the start of the demo, none twice.
        Assert.Equal(demoFrom, tiled.Min(b => b.StartTime));
        Assert.Equal(tiled.Count, tiled.Select(b => b.StartTime).Distinct().Count());
        Assert.Equal((int)(realFrom.AddHours(24 * 45) - demoFrom).TotalHours, tiled.Count);
        // A copy keeps its day of the week and its hour.
        var copy = tiled.First(b => b.StartTime == realFrom.AddDays(-42));
        Assert.Equal(hours[0].TotalBags, copy.TotalBags);
        Assert.Equal(realFrom.DayOfWeek, copy.StartTime.DayOfWeek);
    }

    [Fact]
    public void A_machine_left_alone_stops_and_the_time_lost_gets_its_cause()
    {
        var start = new DateTime(2026, 11, 2, 6, 0, 0);
        var buckets = Enumerable.Range(0, 8).Select(h => new ProductionBucket
        {
            MachineId = "PC01", StartTime = start.AddHours(h), EndTime = start.AddHours(h + 1), ShiftId = 1, TargetNetWeight = 500,
            TotalBags = 2400, BagsInTolerance = 2400, ObservedMinutes = 60, RunMinutes = 60, NominalRate = 50, IdealMinutes = 48, RatedRunMinutes = 60,
            SteadyBags = 2400, SteadyMinutes = 60,
        }).ToList();
        var before = EmployeeProfiles.Of(buckets);
        var q = DemoMachines.Apply(buckets, new[]
        {
            new DemoMachineEffect("PC01", start, start.AddHours(2), 0, 1, 0, "OPERATEUR", "Poste non remplacé"),
            new DemoMachineEffect("PC01", start.AddHours(4), start.AddHours(8), 1, 0.85, 0.02, "REGLAGE", "Remplaçant"),
        }, new RotationPlant());
        var after = EmployeeProfiles.Of(buckets);
        Assert.Equal(0, buckets[0].RunMinutes);
        Assert.Equal(0, buckets[1].TotalBags);
        Assert.True(after.Trs < before.Trs - 20, $"TRS {before.Trs} -> {after.Trs}");
        Assert.True(after.Quality < before.Quality);
        var stop = Assert.Single(q, x => x.CauseCode == "OPERATEUR");
        Assert.Equal(120, stop.Minutes, 3);
    }

    [Fact]
    public void The_profiles_differ_from_one_person_to_the_next()
    {
        var p = Generate();
        var machines = DemoMachines.Synthetic(Machines, new RotationPlant(), From, Now);
        var stops = DemoMachines.Apply(machines, p.Effects, new RotationPlant());
        var r = new PresenceReport.Result(From, To, p.Sheets, Array.Empty<PresenceEvent>(), Array.Empty<UnstaffedMachine>(),
            PresenceAnalysis.Acting(p.Sheets, Lines.ToDictionary(l => l.Id)), new Dictionary<ActingRecord, ActingPerformance>(),
            Array.Empty<RepeatLateness>(), Lines.ToDictionary(l => l.Id), null) { Lots = machines, Qualifications = stops };
        var profiles = EmployeeProfiles.Build(r, p.Waste, new RotationPlant());
        var scores = profiles.Select(EmployeeScore.Of).ToList();
        Assert.True(profiles.Count(x => x.StepUps > 0) >= 10);
        Assert.Contains(profiles, x => x.Skills.Any(s => s.Level >= SkillLevel.Forme && StaffFunctions.Rank(s.Function) > StaffFunctions.Rank(x.Function)));
        var overall = scores.Where(s => s.Overall != null).Select(s => s.Overall!.Value).ToList();
        Assert.True(overall.Max() - overall.Min() > 15, $"notes de {overall.Min():0} à {overall.Max():0}");
        Assert.True(scores.Select(s => s.Readiness).Distinct().Count() >= 3);
    }
}
