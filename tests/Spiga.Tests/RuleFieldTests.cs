using Spiga.Core.Security;
using Spiga.Core.Staff;
using Xunit;

namespace Spiga.Tests;

// The numbers of Administration › Règles: an emptied field is not 0.
public class RuleFieldTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1441")]
    [InlineData("2.5")]
    [InlineData("abc")]
    public void A_wrong_value_is_refused_naming_the_field(string? typed)
        => Assert.Contains("« Machine déconnectée, durée sans donnée »", AttentionRules.OfflineField.Parse(typed).Problem);

    [Fact]
    public void Zero_is_accepted_when_typed_and_only_where_it_means_something()
    {
        foreach (var f in new[] { AttentionRules.TrsBagsField, AttentionRules.ToleranceField("Retards répétés") })
        {
            Assert.Equal((0d, null), f.Parse("0"));
            Assert.Contains("est vide", f.Parse("").Problem);
        }
        foreach (var f in new[] { AttentionRules.StopField, AttentionRules.TrsListedField, AttentionRules.CountField("X"), AttentionRules.WindowField("X", WindowUnit.Jours) })
            Assert.NotNull(f.Parse("0").Problem);
        // Empty = the red band of the dashboard, as said beside the field.
        Assert.Equal((null, null), AttentionRules.TrsPointsField.Parse(""));
        Assert.Equal((2.5, null), AttentionRules.TrsPointsField.Parse("2.5"));
    }

    [Fact]
    public async Task An_emptied_overtime_limit_is_refused_and_a_typed_zero_means_no_limit()
    {
        Assert.Contains("« Limite d'heures sup. par personne et par mois » est vide", OvertimeService.LimitField.Parse("").Problem);
        Assert.Equal((0d, null), OvertimeService.LimitField.Parse("0"));
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Overtime.SetLimitAsync(admin, 20);
        foreach (var wrong in new int?[] { null, -1, 201 })
        {
            var e = await Assert.ThrowsAsync<RuleViolationException>(() => app.Overtime.SetLimitAsync(admin, wrong));
            Assert.Contains("« Limite d'heures sup. par personne et par mois »", e.Message);
            Assert.Equal(20, (await app.Overtime.RuleAsync()).MonthlyLimitHours);
        }
        await app.Overtime.SetLimitAsync(admin, 0);
        Assert.Equal(0, (await app.Overtime.RuleAsync()).MonthlyLimitHours);
    }

    public static TheoryData<string, Action<AttentionRules>> Wrong => new()
    {
        { "Machine déconnectée, durée sans donnée", r => r.Machines.OfflineMinutes = 0 },
        { "Machine à l'arrêt, durée de l'arrêt", r => r.Machines.StopMinutes = 0 },
        { "TRS trop bas, points sous la cible", r => r.Machines.TrsPointsBelowTarget = 101 },
        { "TRS trop bas, production minimale", r => r.Machines.TrsMinBags = -1 },
        { "TRS trop bas, machines listées", r => r.Machines.TrsMaxListed = 0 },
        { "Retards répétés, tolérance", r => r.Personnel.Lateness.ToleranceMinutes = 481 },
        { "Absences répétées, nombre de fois", r => r.Personnel.Absence.Count = 0 },
        { "Départs avant la fin du poste, période", r => r.Personnel.EarlyLeave.Window = 0 },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task The_service_refuses_it_too_and_saves_nothing(string field, Action<AttentionRules> change)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var rules = await app.Rules.AttentionAsync();
        Assert.Null(rules.Problem());
        change(rules);
        var e = await Assert.ThrowsAsync<RuleViolationException>(() => app.Rules.SetAttentionAsync(admin, rules));
        Assert.Contains($"« {field} »", e.Message);
        Assert.Null((await app.Rules.AttentionAsync()).Problem());
        Assert.DoesNotContain(await app.AuditAsync(), a => a.Action == Spiga.Core.Audit.AuditActions.AttentionRulesChanged);
    }
}
