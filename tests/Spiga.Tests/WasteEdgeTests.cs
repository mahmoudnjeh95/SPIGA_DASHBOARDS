using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;

namespace Spiga.Tests;

// Waste entries (A1 / A2): the limits of each field, every illegal move of
// the workflow, and what each action leaves in the revisions and the audit.
public class WasteEdgeTests
{
    private static readonly DateTime Today = new(2026, 11, 17);

    private static WasteDraft Pack(double qty = 4, string unit = WasteUnits.Kg, string reason = "Réglage machine", string comment = "",
        int shift = 1, DateTime? date = null, string? machine = "PC01")
        => new(WasteKind.Emballage, date ?? Today, shift, machine, null, qty, unit, reason, comment);

    private static WasteDraft Product(string? sector = Sectors.PateCourte, double qty = 4, string reason = "Démarrage de ligne", int shift = 1)
        => new(WasteKind.Produit, Today, shift, null, sector, qty, WasteUnits.Kg, reason, "");

    // ---------- fields ----------

    [Theory]
    [InlineData(0.0, WasteUnits.Kg)]
    [InlineData(-1.0, WasteUnits.Kg)]
    [InlineData(double.NaN, WasteUnits.Kg)]
    [InlineData(double.PositiveInfinity, WasteUnits.Kg)]
    [InlineData(double.NegativeInfinity, WasteUnits.Kg)]
    [InlineData(100_000.001, WasteUnits.Kg)]
    [InlineData(100.001, WasteUnits.Tonne)]
    [InlineData(0.0005, WasteUnits.Kg)]
    [InlineData(1.2345, WasteUnits.Kg)]
    public async Task Impossible_quantities_are_refused(double qty, string unit)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(qty, unit)));
        Assert.Empty(await app.Waste.ListAsync(null, Today, Today));
    }

    [Theory]
    [InlineData(0.001, WasteUnits.Kg, 0.001)]
    [InlineData(100_000.0, WasteUnits.Kg, 100_000.0)]
    [InlineData(100.0, WasteUnits.Tonne, 100_000.0)]
    [InlineData(0.125, WasteUnits.Tonne, 125.0)]
    public async Task Limit_quantities_are_accepted_and_converted(double qty, string unit, double kg)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var entry = await app.WasteService.AddAsync(admin, Pack(qty, unit));
        Assert.Equal(kg, entry.QuantityKg, 6);
        Assert.Equal(qty, (await app.Waste.GetAsync(entry.Id))!.Quantity, 6);
    }

    [Theory]
    [InlineData("lb")]
    [InlineData("KG")]
    [InlineData("")]
    [InlineData("g")]
    public async Task Unknown_units_are_refused(string unit)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(unit: unit)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Motif inventé")]
    [InlineData("réglage machine")]
    [InlineData("Démarrage de ligne")]
    public async Task Only_a_packaging_reason_of_the_list_is_accepted(string reason)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(reason: reason)));
    }

    [Fact]
    public async Task Autre_needs_a_comment_and_comments_stop_at_500_characters()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(reason: "Autre")));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(reason: "Autre", comment: "   ")));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(comment: new string('x', 501))));
        var ok = await app.WasteService.AddAsync(admin, Pack(reason: "Autre", comment: "  " + new string('x', 496) + "  "));
        Assert.Equal(496, ok.Comment.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(-1)]
    public async Task Unknown_postes_are_refused(int shift)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(shift: shift)));
    }

    [Fact]
    public async Task Future_days_unknown_machines_and_unknown_sectors_are_refused()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(date: Today.AddDays(1))));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(machine: "XX99")));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(machine: null)));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(machine: "pc01")));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Product(sector: "Biscuits")));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Product(sector: null)));
        // Product reasons are not packaging reasons and the other way round.
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Product(reason: "Réglage machine")));
    }

    [Fact]
    public async Task The_night_poste_in_progress_after_midnight_is_entered_on_the_day_before()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        app.Clock.Now = new DateTime(2026, 11, 18, 2, 0, 0);
        var entry = await app.WasteService.AddAsync(admin, Pack(shift: 3, date: Today));
        Assert.Equal(Today, entry.ProductionDate);
        // The 18th is still in the future for the waste entries at 02:00.
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(admin, Pack(shift: 1, date: Today.AddDays(1))));
    }

    [Fact]
    public async Task Late_entries_need_their_right_from_the_eighth_day()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        await app.WasteService.AddAsync(chef, Pack(date: Today.AddDays(-7)));
        var error = await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.AddAsync(chef, Pack(date: Today.AddDays(-8))));
        Assert.Contains("7 jours", error.Message);
        await app.WasteService.AddAsync(admin, Pack(date: Today.AddDays(-365)));
    }

    // ---------- workflow ----------

    private static async Task<(TestApp App, Actor Op, Actor Chef, Actor Chef2, Actor Admin, WasteEntry Entry)> DraftAsync()
    {
        var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var op = await app.UserAsync(admin, "op.b", "operateur");
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var chef2 = await app.UserAsync(admin, "chef.b2", "chef-equipe");
        var entry = await app.WasteService.AddAsync(op, Pack());
        return (app, op, chef, chef2, admin, entry);
    }

    [Fact]
    public async Task A_draft_cannot_be_cancelled_and_a_validated_entry_cannot_be_deleted()
    {
        var (app, op, chef, _, admin, entry) = await DraftAsync();
        using var _app = app;
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.CancelAsync(admin, entry.Id, 1, "Doublon"));
        await app.WasteService.ValidateAsync(chef, entry.Id, 1);
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.DeleteAsync(admin, entry.Id, 2));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.DeleteAsync(op, entry.Id, 2));
    }

    [Fact]
    public async Task A_cancelled_entry_is_final()
    {
        var (app, op, chef, _, admin, entry) = await DraftAsync();
        using var _app = app;
        await app.WasteService.ValidateAsync(chef, entry.Id, 1);
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.CancelAsync(admin, entry.Id, 2, ""));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.CancelAsync(admin, entry.Id, 2, new string('x', 301)));
        await app.WasteService.CancelAsync(admin, entry.Id, 2, "Saisi deux fois");

        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.CancelAsync(admin, entry.Id, 3, "Encore"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.UpdateAsync(admin, entry.Id, 3, Pack(qty: 5), "Correction"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.DeleteAsync(admin, entry.Id, 3));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ValidateAsync(chef, entry.Id, 3));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ReturnAsync(chef, entry.Id, 3, "x"));
        var stored = (await app.Waste.GetAsync(entry.Id))!;
        Assert.Equal(WasteStatus.Annulee, stored.Status);
        Assert.False(stored.Counts);
        Assert.Equal("Saisi deux fois", stored.CancelReason);
        Assert.Empty(await app.WasteService.ForDashboardAsync(admin, Today, Today));
    }

    [Fact]
    public async Task Sending_back_needs_a_comment_another_person_and_a_draft()
    {
        var (app, op, chef, _, admin, entry) = await DraftAsync();
        using var _app = app;
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ReturnAsync(chef, entry.Id, 1, "   "));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.ReturnAsync(op, entry.Id, 1, "x"));
        var own = await app.WasteService.AddAsync(chef, Pack(machine: "PC02"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ReturnAsync(chef, own.Id, 1, "x"));

        await app.WasteService.ReturnAsync(chef, entry.Id, 1, "Quantité à revoir");
        // Sent back: not validated until resubmitted.
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ValidateAsync(chef, entry.Id, 2));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ReturnAsync(chef, entry.Id, 2, "Encore"));
        Assert.Single(await app.WasteService.ReturnedToAsync(op));
        Assert.Empty(await app.WasteService.ReturnedToAsync(chef));
    }

    [Fact]
    public async Task Validating_twice_with_the_same_version_is_harmless()
    {
        var (app, _, chef, _, _, entry) = await DraftAsync();
        using var _app = app;
        await app.WasteService.ValidateAsync(chef, entry.Id, 1);
        await app.WasteService.ValidateAsync(chef, entry.Id, 2);
        Assert.Equal(2, (await app.Waste.ListRevisionsAsync(entry.Id)).Count);
        Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.EntryValidated);
    }

    [Fact]
    public async Task A_stale_version_is_refused_for_every_action()
    {
        var (app, op, chef, _, admin, entry) = await DraftAsync();
        using var _app = app;
        await app.WasteService.UpdateAsync(op, entry.Id, 1, Pack(qty: 5), null);
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.UpdateAsync(op, entry.Id, 1, Pack(qty: 6), null));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ValidateAsync(chef, entry.Id, 1));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ReturnAsync(chef, entry.Id, 1, "x"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.DeleteAsync(op, entry.Id, 1));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.UpdateAsync(op, entry.Id, 99, Pack(qty: 6), null));
        Assert.Equal(5, (await app.Waste.GetAsync(entry.Id))!.Quantity);
    }

    [Fact]
    public async Task The_kind_of_an_entry_never_changes()
    {
        var (app, op, _, _, _, entry) = await DraftAsync();
        using var _app = app;
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.UpdateAsync(op, entry.Id, 1, Product(), null));
    }

    [Fact]
    public async Task A_deleted_entry_is_gone_from_lists_and_actions_but_its_trace_remains()
    {
        var (app, op, chef, _, admin, entry) = await DraftAsync();
        using var _app = app;
        await app.WasteService.DeleteAsync(op, entry.Id, 1);
        Assert.Null(await app.Waste.GetAsync(entry.Id));
        Assert.Empty(await app.WasteService.ListAsync(admin, WasteKind.Emballage, Today, null));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ValidateAsync(chef, entry.Id, 2));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.HistoryAsync(admin, entry.Id));
        Assert.Contains(await app.AuditAsync(), e => e.Action == AuditActions.EntryDeleted && e.UserLogin == "op.b");
    }

    [Fact]
    public async Task Without_the_second_validator_rule_the_author_may_validate()
    {
        var (app, _, chef, _, admin, _) = await DraftAsync();
        using var _app = app;
        var own = await app.WasteService.AddAsync(chef, Pack(machine: "PC02"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ValidateAsync(chef, own.Id, 1));
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { RequireSecondValidator = false });
        await app.WasteService.ValidateAsync(chef, own.Id, 1);
        Assert.Equal(WasteStatus.Validee, (await app.Waste.GetAsync(own.Id))!.Status);
    }

    [Fact]
    public async Task An_operator_cannot_correct_cancel_or_see_the_history_outside_its_scope()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var opPc = await app.UserAsync(admin, "op.pc", "operateur", TestApp.Sector(Sectors.PateCourte));
        var opCc = await app.UserAsync(admin, "op.cc", "operateur", TestApp.Sector(Sectors.Couscous));
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var entry = await app.WasteService.AddAsync(opPc, Pack());
        await app.WasteService.ValidateAsync(chef, entry.Id, 1);

        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.UpdateAsync(opPc, entry.Id, 2, Pack(qty: 5), "Erreur"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.CancelAsync(opPc, entry.Id, 2, "Erreur"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.CancelAsync(chef, entry.Id, 2, "Erreur"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.HistoryAsync(opCc, entry.Id));
        // Its author still reads its history.
        Assert.Equal(2, (await app.WasteService.HistoryAsync(opPc, entry.Id)).Count);
        // The operator cannot validate at all.
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.OpenAsync(opPc, Today, Today));
        Assert.Equal(0, await app.WasteService.PendingValidationCountAsync(opPc, Today, Today));
    }

    [Fact]
    public async Task An_entry_cannot_be_moved_out_of_its_authors_scope()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var op = await app.UserAsync(admin, "op.pc", "operateur", TestApp.Sector(Sectors.PateCourte));
        var entry = await app.WasteService.AddAsync(op, Pack());
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.WasteService.UpdateAsync(op, entry.Id, 1, Pack(machine: "CC01"), null));
        Assert.Equal("PC01", (await app.Waste.GetAsync(entry.Id))!.MachineId);
    }

    [Fact]
    public async Task Every_state_of_an_entry_is_kept_in_order_in_its_revisions()
    {
        var (app, op, chef, _, admin, entry) = await DraftAsync();
        using var _app = app;
        await app.WasteService.ReturnAsync(chef, entry.Id, 1, "Quantité ?");
        await app.WasteService.UpdateAsync(op, entry.Id, 2, Pack(qty: 6), null);
        await app.WasteService.ValidateAsync(chef, entry.Id, 3);
        await app.WasteService.UpdateAsync(admin, entry.Id, 4, Pack(qty: 7), "Pesée refaite");
        await app.WasteService.CancelAsync(admin, entry.Id, 5, "Doublon");

        var revisions = await app.WasteService.HistoryAsync(admin, entry.Id);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, revisions.Select(r => r.Version));
        Assert.Equal(new[] { WasteStatus.Brouillon, WasteStatus.Renvoyee, WasteStatus.Brouillon, WasteStatus.Validee, WasteStatus.Validee, WasteStatus.Annulee },
            revisions.Select(r => r.Status));
        Assert.Equal(new[] { "op.b", "chef.b", "op.b", "chef.b", "admin", "admin" }, revisions.Select(r => r.UserLogin));
        Assert.Equal("Pesée refaite", revisions[4].Note);
        Assert.Contains("7 kg", revisions[4].Snapshot);
    }

    [Fact]
    public async Task Product_waste_totals_only_count_entries_not_cancelled()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var a = await app.WasteService.AddAsync(admin, Product(qty: 10));
        var b = await app.WasteService.AddAsync(admin, Product(qty: 0.5));
        await app.WasteService.ValidateAsync(chef, b.Id, 1);
        await app.WasteService.CancelAsync(admin, b.Id, 2, "Erreur de secteur");
        var counted = await app.WasteService.ForDashboardAsync(admin, Today, Today);
        Assert.Equal(10, counted.Sum(e => e.QuantityKg));
        Assert.Equal(a.Id, Assert.Single(counted).Id);
    }
}
