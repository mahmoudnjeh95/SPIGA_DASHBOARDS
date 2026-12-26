using Spiga.Core.Audit;
using Spiga.Core.Security;
using Spiga.Core.Waste;

namespace Spiga.Tests;

public class WasteRuleTests
{
    private static readonly DateTime Today = new(2026, 11, 17); // TestApp's clock: 10:00, poste 1

    private static WasteDraft Draft(int shift, DateTime? date = null, double kg = 5)
        => new(WasteKind.Emballage, date ?? Today, shift, "PC01", null, kg, WasteUnits.Kg, "Réglage machine", "");

    [Fact]
    public void Limits_are_as_before_by_default_and_follow_the_setting()
    {
        bool Asks(WasteKind kind, string kg, WasteRule? rule)
            => WasteFormCheck.Of(new WasteFormInput(kind, "x", kg, WasteUnits.Kg, "Réglage machine", ""), rule).AsksConfirmation;
        Assert.False(Asks(WasteKind.Emballage, "200", null));
        Assert.True(Asks(WasteKind.Emballage, "201", null));
        Assert.False(Asks(WasteKind.Produit, "5000", null));
        Assert.True(Asks(WasteKind.Produit, "5001", null));
        var rule = new WasteRule { PackagingLimitKg = 50, ProductLimitKg = 1000 };
        Assert.True(Asks(WasteKind.Emballage, "51", rule));
        Assert.False(Asks(WasteKind.Produit, "1000", rule));
        Assert.True(Asks(WasteKind.Produit, "1001", rule));
        Assert.NotNull(new WasteRule { PackagingLimitKg = 0 }.Problem());
        Assert.NotNull(new WasteRule { ProductLimitKg = 100_001 }.Problem());
    }

    [Fact]
    public async Task A_poste_not_started_is_accepted_by_default_and_refused_by_the_service_once_switched_off()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var early = await app.WasteService.AddAsync(admin, Draft(3));

        await app.Rules.SetWasteAsync(admin, new WasteRule { AllowNotStarted = false });
        var refused = await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Draft(3)));
        Assert.Contains("22:00", refused.Message);
        var now = await app.WasteService.AddAsync(admin, Draft(1));
        // Nor by moving an entry there; the one made before can still be corrected.
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.UpdateAsync(admin, now.Id, 1, Draft(2), null));
        await app.WasteService.UpdateAsync(admin, early.Id, 1, Draft(3, kg: 6), null);
        // The night poste of yesterday has started.
        await app.WasteService.AddAsync(admin, Draft(3, Today.AddDays(-1)));
        app.Clock.Now = Today.AddHours(22);
        await app.WasteService.AddAsync(admin, Draft(3));
    }

    [Fact]
    public async Task The_setting_needs_the_right_and_is_audited()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe", TestApp.Team("Equipe B"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Rules.SetWasteAsync(chef, new WasteRule { ProductLimitKg = 1 }));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Rules.SetWasteAsync(admin, new WasteRule { ProductLimitKg = 0 }));
        await app.Rules.SetWasteAsync(admin, new WasteRule());
        Assert.DoesNotContain(await app.AuditAsync(), e => e.Action == AuditActions.WasteRuleChanged);
        await app.Rules.SetWasteAsync(admin, new WasteRule { ProductLimitKg = 1000 });
        var entry = Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.WasteRuleChanged);
        Assert.Contains("5000 kg (produit)", entry.OldValue);
        Assert.Contains("1000 kg (produit)", entry.NewValue);
        Assert.Equal(1000, (await app.Rules.WasteAsync()).ProductLimitKg);
    }
}
