using Spiga.Core.Audit;
using Spiga.Core.Security;
using Spiga.Core.Staff;
using Spiga.Core.Waste;
using Spiga.UI.Services;
using Xunit;

namespace Spiga.Tests;

// The two settings of the promotion mark (Administration › Règles): sick
// leave (M) and work accidents (AT) lower it, or not.
public class PromotionMarkTests
{
    private static readonly DateTime Day = new(2026, 9, 1);

    // One poste a day, in this order; '.' = present.
    private static EmployeeProfile Profile(string postes, PromotionRule? rule = null)
    {
        var sheets = new List<AttendanceSheet>();
        foreach (var (code, i) in postes.Split(' ').Select((c, i) => (c, i)))
        {
            var s = new AttendanceSheet { Id = i + 1, ProductionDate = Day.AddDays(i), ShiftId = 1, Team = "Equipe B", Status = SheetStatus.Validee };
            var l = new AttendanceLine { EmployeeId = 1, FullName = "P1", Function = StaffFunction.Nettoyage, HomeTeam = "Equipe B", Status = LineStatus.Present, EntryAt = s.Start, ExitAt = s.End };
            if (code != ".")
                (l.Status, l.Absence, l.EntryAt, l.ExitAt) = (LineStatus.Absent, Enum.Parse<AbsenceCode>(code), null, null);
            s.Lines.Add(l);
            sheets.Add(s);
        }
        var r = new PresenceReport.Result(Day, Day.AddDays(sheets.Count), sheets, Array.Empty<PresenceEvent>(), Array.Empty<UnstaffedMachine>(),
            Array.Empty<ActingRecord>(), new Dictionary<ActingRecord, ActingPerformance>(), Array.Empty<RepeatLateness>(),
            new Dictionary<int, ProductionLine>(), null);
        if (rule != null)
            r = r with { Promotion = rule };
        return EmployeeProfiles.Build(r, Array.Empty<WasteEntry>(), new FakePlant()).Single();
    }

    // 57 postes worked, 1 A, 2 M, 1 AT, 1 C: due = the postes that count.
    private static readonly string Postes = "A . M . M . AT . C " + string.Join(' ', Enumerable.Repeat(".", 53));

    [Theory]
    [InlineData(true, true, 61, 27)]
    [InlineData(false, true, 59, 1)]
    [InlineData(true, false, 60, 27)]
    [InlineData(false, false, 58, 1)]
    public void Each_switch_leaves_its_absence_out_of_the_mark(bool sick, bool accident, int due, int bradford)
    {
        var p = Profile(Postes, new PromotionRule { CountSickLeave = sick, CountWorkAccident = accident });
        Assert.Equal(100.0 * 57 / due, p.Presence.Rate!.Value, 6);
        Assert.Equal(bradford, p.Presence.Bradford);
        Assert.Equal(100 - 5 * (100 - 100.0 * 57 / due), EmployeeScore.Of(p).Presence.Score!.Value, 6);
        // What was pointed is still counted and shown.
        Assert.Equal((1, 2, 1, 1), (p.Presence.A, p.Presence.M, p.Presence.AT, p.Presence.C));
    }

    [Fact]
    public void By_default_the_mark_is_the_one_of_before()
    {
        var before = EmployeeScore.Of(Profile(Postes));
        var on = EmployeeScore.Of(Profile(Postes, new PromotionRule { CountSickLeave = true, CountWorkAccident = true }));
        Assert.Equal(before.Overall, on.Overall);
        Assert.Equal("congés exclus", new PromotionRule().Excluded);
    }

    // Leaving an absence out can only help: "A M A" is one spell of A, not
    // two, once M is out.
    [Theory]
    [InlineData("A M A A M A A A A . . . . . . . . . . .")]
    [InlineData("A AT A A A A AT A . . . . . . . . . . .")]
    [InlineData("M . M . M . M . . . . .")]
    [InlineData("AT M A . . .")]
    public void Leaving_an_absence_out_never_lowers_the_mark(string postes)
    {
        // Short histories: judged whatever the minimum of postes.
        double Mark(bool m, bool at) => EmployeeScore.Of(Profile(postes, new PromotionRule { CountSickLeave = m, CountWorkAccident = at, MinPostes = 0 })).Overall!.Value;
        var all = Mark(true, true);
        Assert.True(Mark(false, true) >= all);
        Assert.True(Mark(true, false) >= all);
        Assert.True(Mark(false, false) >= Math.Max(Mark(false, true), Mark(true, false)));
    }

    [Fact]
    public async Task The_setting_needs_the_right_and_every_change_is_in_the_audit_log()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Rules.SetPromotionAsync(chef, new PromotionRule { CountSickLeave = false }));
        Assert.True((await app.Rules.PromotionAsync()) is { CountSickLeave: true, CountWorkAccident: true });

        // The same values again write nothing.
        await app.Rules.SetPromotionAsync(admin, new PromotionRule());
        Assert.DoesNotContain(await app.AuditAsync(), e => e.Action == AuditActions.PromotionRuleChanged);

        await app.Rules.SetPromotionAsync(admin, new PromotionRule { CountSickLeave = false });
        Assert.True((await app.Rules.PromotionAsync()) is { CountSickLeave: false, CountWorkAccident: true });
        var entry = Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.PromotionRuleChanged);
        Assert.Equal("Maladie (M) : baisse la note ; accident du travail (AT) : baisse la note ; note à partir de 10 postes travaillés", entry.OldValue);
        Assert.Equal("Maladie (M) : sans effet sur la note ; accident du travail (AT) : baisse la note ; note à partir de 10 postes travaillés", entry.NewValue);
    }

    [Fact]
    public void Under_the_minimum_of_postes_there_is_no_mark_and_no_verdict()
    {
        // 9 worked, whatever the absences beside them; the tenth gives a mark.
        var few = EmployeeScore.Of(Profile("A M C " + string.Join(' ', Enumerable.Repeat(".", 9))));
        Assert.True(few.TooFew);
        Assert.Null(few.Overall);
        Assert.Equal(Readiness.TooFew, few.Readiness);
        Assert.Empty(few.Checks);
        Assert.Equal("9 postes travaillés sur la période, il en faut 10 pour une note", few.TooFewDetail);
        // What was pointed stays readable.
        Assert.NotNull(few.Presence.Score);

        var enough = EmployeeScore.Of(Profile(string.Join(' ', Enumerable.Repeat(".", 10))));
        Assert.False(enough.TooFew);
        Assert.NotNull(enough.Overall);
        Assert.NotEqual(Readiness.TooFew, enough.Readiness);
    }

    [Fact]
    public void A_minimum_of_zero_gives_everyone_a_mark()
    {
        var one = EmployeeScore.Of(Profile(".", new PromotionRule { MinPostes = 0 }));
        Assert.False(one.TooFew);
        Assert.NotNull(one.Overall);
        Assert.False(EmployeeScore.Of(Profile("A A", new PromotionRule { MinPostes = 0 })).TooFew);
    }

    [Fact]
    public async Task The_minimum_is_ten_for_a_rule_saved_before_it_existed_and_is_checked_and_audited()
    {
        Assert.Equal(10, System.Text.Json.JsonSerializer.Deserialize<PromotionRule>("{\"CountSickLeave\":false,\"CountWorkAccident\":true}")!.MinPostes);

        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Rules.SetPromotionAsync(admin, new PromotionRule { MinPostes = -1 }));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Rules.SetPromotionAsync(admin, new PromotionRule { MinPostes = 301 }));

        await app.Rules.SetPromotionAsync(admin, new PromotionRule { MinPostes = 0 });
        Assert.Equal(0, (await app.Rules.PromotionAsync()).MinPostes);
        var entry = Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.PromotionRuleChanged);
        Assert.EndsWith("note à partir de 10 postes travaillés", entry.OldValue);
        Assert.EndsWith("note sans minimum de postes", entry.NewValue);
    }

    [Fact]
    public void Texts_are_in_french_figures()
    {
        var s = EmployeeScore.Of(Profile("A . . . . ."));
        Assert.Contains("83,3 %", s.Presence.Summary);
    }
}
