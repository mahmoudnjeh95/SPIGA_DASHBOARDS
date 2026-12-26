using Spiga.Core.Audit;
using Spiga.Core.Security;
using Spiga.Core.Staff;
using Xunit;

namespace Spiga.Tests;

// « Taux d'absence », with the congés or without (Administration › Règles).
public class AbsenceRateTests
{
    private static AttendanceLine Line(LineStatus status, AbsenceCode? code = null) => new() { Status = status, Absence = code };

    // 6 present, 1 A, 1 M, 2 C, and two nobody counts.
    private static readonly AttendanceLine[] Lines = Enumerable.Range(0, 6).Select(_ => Line(LineStatus.Present))
        .Concat(new[]
        {
            Line(LineStatus.Absent, AbsenceCode.A), Line(LineStatus.Absent, AbsenceCode.M), Line(LineStatus.Absent, AbsenceCode.C),
            Line(LineStatus.Absent, AbsenceCode.C), Line(LineStatus.AConfirmer), Line(LineStatus.Ailleurs),
        }).ToArray();

    [Fact]
    public void The_conges_count_by_default_and_are_left_out_of_both_sides_when_switched_off()
    {
        var with = new AbsenceRateRule().Of(Lines);
        Assert.Equal((4, 10, 0), (with.Absent, with.Pointed, with.LeaveLeftOut));
        Assert.Equal(40, with.Percent);

        var without = new AbsenceRateRule { CountLeave = false }.Of(Lines);
        Assert.Equal((2, 8, 2), (without.Absent, without.Pointed, without.LeaveLeftOut));
        Assert.Equal(25, without.Percent);
    }

    [Fact]
    public void Nobody_expected_is_no_rate_rather_than_zero()
    {
        Assert.Null(new AbsenceRateRule().Of(Array.Empty<AttendanceLine>()).Percent);
        Assert.Null(new AbsenceRateRule { CountLeave = false }.Of(new[] { Line(LineStatus.Absent, AbsenceCode.C) }).Percent);
    }

    [Fact]
    public async Task The_setting_needs_the_right_and_every_change_is_in_the_audit_log()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Rules.SetAbsenceRateAsync(chef, new AbsenceRateRule { CountLeave = false }));
        Assert.True((await app.Rules.AbsenceRateAsync()).CountLeave);

        await app.Rules.SetAbsenceRateAsync(admin, new AbsenceRateRule());
        Assert.DoesNotContain(await app.AuditAsync(), e => e.Action == AuditActions.AbsenceRateRuleChanged);

        await app.Rules.SetAbsenceRateAsync(admin, new AbsenceRateRule { CountLeave = false });
        Assert.False((await app.Rules.AbsenceRateAsync()).CountLeave);
        var entry = Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.AbsenceRateRuleChanged);
        Assert.Equal("Congés (C) : comptés dans le taux d'absence", entry.OldValue);
        Assert.Equal("Congés (C) : non comptés dans le taux d'absence", entry.NewValue);
    }
}
