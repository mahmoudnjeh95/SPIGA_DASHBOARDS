using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;

namespace Spiga.Tests;

// Product waste belongs to a whole sector: an account limited to platforms
// (or machines) that do not hold every machine of the sector neither sees nor
// touches it. TestPlant: CC01 alone in Couscous, PC01 and PC02 in Pâte courte.
public class WasteScopeTests
{
    private static readonly DateTime Today = new(2026, 11, 17);

    private static WasteDraft Produit(string sector, double kg = 10)
        => new(WasteKind.Produit, Today, 1, null, sector, kg, WasteUnits.Kg, "Démarrage de ligne", "");

    private static Platform Of(string name, params (string Id, string Sector)[] machines)
        => new() { Id = 1, Name = name, Machines = machines.Select(m => new PlatformMachine(m.Id, m.Sector)).ToList() };

    private static readonly Platform Mixed = Of("Multi", ("CC01", Sectors.Couscous), ("PC01", Sectors.PateCourte));
    private static readonly Platform WholePate = Of("Pâte courte", ("PC01", Sectors.PateCourte), ("PC02", Sectors.PateCourte));

    private static Actor Holder(DataScope scope, params string[] permissions)
        => new(new AppUser { Id = 50, Login = "holder", DisplayName = "H" }, new[]
        {
            new Actor.Grant(new Role { Id = 50, Name = "R", Permissions = new PermissionSet(permissions) }, new RoleAssignment { RoleId = 50, Scope = scope }),
        });

    private static readonly string[] All =
    {
        Perm.View(Modules.SaisieDechets), Perm.View(Modules.Dechets), Perm.DechetsSaisir, Perm.DechetsProduit, Perm.DechetsValider,
        Perm.DechetsAutrui, Perm.DechetsCorriger, Perm.DechetsAutresPostes,
    };

    [Fact]
    public void Platforms_open_a_sector_only_when_they_hold_all_its_machines()
    {
        var pc = new[] { "PC01", "PC02" };
        bool Wide(DataScope scope, string? team = null, IReadOnlyCollection<string>? machines = null)
            => Holder(scope, Perm.DechetsProduit).AllowsSectorWide(Perm.DechetsProduit, Sectors.PateCourte, team, machines ?? pc);

        Assert.True(Wide(DataScope.Everything));
        Assert.True(Wide(TestApp.Team("Equipe B"), "Equipe B"));
        Assert.False(Wide(TestApp.Team("Equipe B"), "Equipe A"));
        Assert.True(Wide(TestApp.Sector(Sectors.PateCourte)));
        Assert.False(Wide(DataScope.Of(null, new[] { Mixed })));
        Assert.False(Wide(DataScope.Of("Equipe B", new[] { Mixed }), "Equipe B"));
        Assert.True(Wide(DataScope.Of("Equipe B", new[] { WholePate }), "Equipe B"));
        Assert.False(Wide(DataScope.Of("Equipe B", new[] { WholePate }), "Equipe A"));
        // A machine added to the plant and to no platform closes the sector again.
        Assert.False(Wide(DataScope.Of(null, new[] { WholePate }), machines: new[] { "PC01", "PC02", "PC03" }));
        // Machines unknown (production database never read): refused.
        Assert.False(Holder(DataScope.Of(null, new[] { WholePate }), Perm.DechetsProduit).AllowsSectorWide(Perm.DechetsProduit, Sectors.PateCourte));
        Assert.False(Wide(DataScope.Of(null, new[] { WholePate }), machines: Array.Empty<string>()));
        var off = WholePate.Clone();
        off.IsActive = false;
        Assert.False(Wide(DataScope.Of(null, new[] { off })));
    }

    [Fact]
    public async Task Platform_only_and_platform_with_team_cannot_reach_the_product_waste_of_the_sector()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var entry = await app.WasteService.AddAsync(admin, Produit(Sectors.PateCourte));
        foreach (var scope in new[] { DataScope.Of(null, new[] { Mixed }), DataScope.Of("Equipe B", new[] { Mixed }) })
        {
            var actor = Holder(scope, All);
            var s = app.WasteService;
            await Assert.ThrowsAsync<AccessDeniedException>(() => s.AddAsync(actor, Produit(Sectors.PateCourte)));
            await Assert.ThrowsAsync<AccessDeniedException>(() => s.UpdateAsync(actor, entry.Id, 1, Produit(Sectors.PateCourte, 11), null));
            await Assert.ThrowsAsync<AccessDeniedException>(() => s.ValidateAsync(actor, entry.Id, 1));
            await Assert.ThrowsAsync<AccessDeniedException>(() => s.ReturnAsync(actor, entry.Id, 1, "à repeser"));
            await Assert.ThrowsAsync<AccessDeniedException>(() => s.DeleteAsync(actor, entry.Id, 1));
            await Assert.ThrowsAsync<AccessDeniedException>(() => s.HistoryAsync(actor, entry.Id));
            Assert.Empty(await s.ListAsync(actor, WasteKind.Produit, Today, null));
            Assert.DoesNotContain(await s.OpenAsync(actor, Today, Today), e => e.Kind == WasteKind.Produit);
            Assert.DoesNotContain(await s.ForDashboardAsync(actor, Today, Today), e => e.Kind == WasteKind.Produit);
            Assert.Equal((await s.OpenAsync(actor, Today, Today)).Count(e => e.CreatedBy != actor.Login), await s.PendingValidationCountAsync(actor, Today, Today));
            Assert.Equal(new[] { Sectors.Couscous }, s.SectorsFor(actor)); // CC01 is all of it here
            Assert.False(s.CanEdit(actor, entry) || s.CanValidate(actor, entry, null) || s.CanReturn(actor, entry));
            // The packaging waste of its own machine stays open to it.
            await s.AddAsync(actor, new WasteDraft(WasteKind.Emballage, Today, 1, "PC01", null, 1, WasteUnits.Kg, "Réglage machine", ""));
        }
    }

    [Fact]
    public async Task Team_only_whole_platform_and_unlimited_accounts_keep_their_access()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        foreach (var scope in new[] { TestApp.Team("Equipe B"), DataScope.Of("Equipe B", new[] { WholePate }), DataScope.Of(null, new[] { WholePate }), DataScope.Everything })
        {
            var actor = Holder(scope, All);
            var entry = await app.WasteService.AddAsync(actor, Produit(Sectors.PateCourte));
            await app.WasteService.UpdateAsync(actor, entry.Id, 1, Produit(Sectors.PateCourte, 12), null);
            Assert.Contains(await app.WasteService.ListAsync(actor, WasteKind.Produit, Today, 1), e => e.Id == entry.Id);
            Assert.Contains(await app.WasteService.ForDashboardAsync(actor, Today, Today), e => e.Id == entry.Id);
            Assert.Contains(Sectors.PateCourte, app.WasteService.SectorsFor(actor));
        }
        // Team-only: still nothing of another team's poste (2 = Equipe A).
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.AddAsync(Holder(TestApp.Team("Equipe B"), All),
            Produit(Sectors.PateCourte) with { ShiftId = 2 }));
    }
}
