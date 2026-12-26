using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;

namespace Spiga.Tests;

// Users, roles and platforms administration: input validation, privilege
// escalation attempts by delegated managers, and the "never without an
// administrator" rule in its less obvious forms.
public class AccessAdminEdgeTests
{
    // ---------- input validation ----------

    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("  Jean.Dupont ", "jean.dupont")]
    [InlineData("op_01-b", "op_01-b")]
    [InlineData("a234567890123456789012345678901234567890", "a234567890123456789012345678901234567890")]
    public void Valid_logins_are_normalised(string typed, string stored)
    {
        Assert.Equal(stored, AccessAdminService.CheckLogin(typed));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("a2345678901234567890123456789012345678901")]
    [InlineData(".abc")]
    [InlineData("-abc")]
    [InlineData("_abc")]
    [InlineData("jean dupont")]
    [InlineData("jean@spiga")]
    [InlineData("jéan")]
    [InlineData("admin'--")]
    [InlineData("<b>x</b>")]
    [InlineData("a\tbc")]
    public void Invalid_logins_are_refused(string? typed)
    {
        Assert.Throws<RuleViolationException>(() => AccessAdminService.CheckLogin(typed!));
    }

    [Fact]
    public async Task Role_names_are_3_to_60_characters_and_unique_whatever_the_case()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync(templates: false);
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateRoleAsync(admin, "ab", "", null));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateRoleAsync(admin, new string('x', 61), "", null));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateRoleAsync(admin, "   ", "", null));
        await app.Admin.CreateRoleAsync(admin, "abc", "", null);
        await app.Admin.CreateRoleAsync(admin, new string('x', 60), "", null);
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateRoleAsync(admin, "ABC", "", null));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateRoleAsync(admin, "administrateur", "", null));
    }

    [Fact]
    public async Task Role_codes_are_unique_even_when_names_differ_only_by_accents_or_signs()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync(templates: false);
        var a = await app.Admin.CreateRoleAsync(admin, "Rôle été", "", null);
        var b = await app.Admin.CreateRoleAsync(admin, "Role ete!", "", null);
        var c = await app.Admin.CreateRoleAsync(admin, "Role-ete", "", null);
        var d = await app.Admin.CreateRoleAsync(admin, "!!!", "", null);
        Assert.Equal("role-ete", a.Code);
        Assert.Equal(3, new[] { a.Code, b.Code, c.Code }.Distinct().Count());
        Assert.Equal("role", d.Code);
    }

    [Fact]
    public async Task A_copied_role_starts_with_the_rights_of_its_source_and_stays_independent()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        var copy = await app.Admin.CreateRoleAsync(admin, "Chef de nuit", "", chef.Id);
        Assert.True(copy.Permissions.SameAs(chef.Permissions));
        await app.Admin.UpdateRoleAsync(admin, copy.Id, new RoleChange(copy.Name, "", true, copy.Permissions.With(Perm.DechetsValider, false), Array.Empty<int>()));
        Assert.True((await app.RoleAsync("chef-equipe")).Permissions.Has(Perm.DechetsValider));
    }

    [Fact]
    public async Task Copying_the_administrator_role_gives_an_ordinary_role_with_every_right()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync(templates: false);
        var system = (await app.Roles.ListAsync()).Single(r => r.IsSystem);
        var copy = await app.Admin.CreateRoleAsync(admin, "Super utilisateur", "", system.Id);
        var stored = (await app.Roles.GetAsync(copy.Id))!;
        Assert.False(stored.IsSystem);
        Assert.Equal(PermissionCatalog.All.Count, stored.Permissions.Count);
    }

    [Fact]
    public async Task A_role_cannot_delegate_the_administrator_role_or_an_unknown_role()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        var system = (await app.Roles.ListAsync()).Single(r => r.IsSystem);
        await Assert.ThrowsAsync<RuleViolationException>(() =>
            app.Admin.UpdateRoleAsync(admin, chef.Id, new RoleChange(chef.Name, "", true, chef.Permissions, new[] { system.Id })));
        await Assert.ThrowsAsync<RuleViolationException>(() =>
            app.Admin.UpdateRoleAsync(admin, chef.Id, new RoleChange(chef.Name, "", true, chef.Permissions, new[] { 99999 })));
    }

    [Fact]
    public async Task Unknown_ids_are_refused_cleanly()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UpdateRoleAsync(admin, 4242, new RoleChange("Rôle x", "", true, new PermissionSet(), Array.Empty<int>())));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.DeleteRoleAsync(admin, 4242));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UpdateUserAsync(admin, 4242, new UserDraft("x", "X", admin.User.Assignments)));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.ResetPasswordAsync(admin, 4242));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UnlockAsync(admin, 4242));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.DeletePlatformAsync(admin, 4242));
        var chef = await app.RoleAsync("chef-equipe");
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin,
            new UserDraft("ghost.role", "X", new[] { new RoleAssignment { RoleId = 4242, Scope = TestApp.Team("Equipe A") } })));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin,
            new UserDraft("ghost.pf", "X", new[] { TestApp.As(chef, DataScope.Of("Equipe A", new[] { new Platform { Id = 4242, Name = "x" } })) })));
    }

    [Fact]
    public async Task A_user_needs_a_name_a_role_and_coherent_dates()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin, new UserDraft("no.name", "  ", new[] { TestApp.As(chef) })));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin, new UserDraft("no.role", "X", Array.Empty<RoleAssignment>())));
        var today = app.Clock.Now.Date;
        var error = await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin,
            new UserDraft("bad.dates", "X", new[] { TestApp.As(chef, from: today, to: today.AddDays(-1)) })));
        Assert.Contains("date de fin", error.Message);
        // A one-day assignment is fine; times are dropped.
        await app.Admin.CreateUserAsync(admin, new UserDraft("one.day", "X", new[] { TestApp.As(chef, from: today.AddHours(15), to: today.AddHours(9)) }));
        var stored = (await app.Users.GetByLoginAsync("one.day"))!.Assignments.Single();
        Assert.Equal(today, stored.ValidFrom);
        Assert.Equal(today, stored.ValidTo);
        Assert.Equal(0, await app.Users.CountAsync() - 2);
    }

    // The form shows every refused field at once; the save refuses the same.
    [Fact]
    public async Task The_check_of_the_form_names_every_refused_field()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        var today = app.Clock.Now.Date;
        async Task<string[]> Wrong(UserDraft draft, bool isNew = true)
            => (await app.Admin.CheckUserAsync(admin, draft, isNew)).Select(p => p.Field).ToArray();

        var noTeam = new RoleAssignment { RoleId = chef.Id, Scope = DataScope.Everything, ValidFrom = today, ValidTo = today.AddDays(-1) };
        var bad = new UserDraft(admin.User.Login.ToUpperInvariant(), " ", new[] { TestApp.As(chef), noTeam });
        Assert.Equal(new[] { "login", "name", "a1.dates", "a1.team" }, await Wrong(bad));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin, bad));
        // The login of an existing account is not typed again.
        Assert.Equal(new[] { "name", "roles" }, await Wrong(new UserDraft(admin.User.Login, "", Array.Empty<RoleAssignment>()), isNew: false));
        Assert.Equal(new[] { "a0.role" }, await Wrong(new UserDraft("ghost.role", "X", new[] { new RoleAssignment { RoleId = 4242 } })));
        Assert.Empty(await Wrong(new UserDraft("chef.b", "Chef", new[] { TestApp.As(chef) })));
        // Nothing is written by a check.
        Assert.Equal(1, await app.Users.CountAsync());
    }

    [Fact]
    public async Task Duplicate_login_is_refused_whatever_the_case_and_spaces()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        await app.Admin.CreateUserAsync(admin, new UserDraft("chef.b", "Chef", new[] { TestApp.As(chef) }));
        foreach (var login in new[] { "chef.b", "CHEF.B", "  Chef.B  " })
            await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreateUserAsync(admin, new UserDraft(login, "X", new[] { TestApp.As(chef) })));
        Assert.Equal(2, await app.Users.CountAsync());
    }

    [Fact]
    public async Task The_temporary_password_is_never_written_to_the_audit_trail()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        var temporary = await app.Admin.CreateUserAsync(admin, new UserDraft("chef.b", "Chef", new[] { TestApp.As(chef) }));
        var reset = await app.Admin.ResetPasswordAsync(admin, (await app.Users.GetByLoginAsync("chef.b"))!.Id);
        var everything = string.Join("|", (await app.AuditAsync()).Select(e => $"{e.Target}{e.Details}{e.OldValue}{e.NewValue}"));
        Assert.DoesNotContain(temporary, everything);
        Assert.DoesNotContain(reset, everything);
        Assert.DoesNotContain("pbkdf2", everything);
    }

    // ---------- self-administration ----------

    [Fact]
    public async Task Nobody_disables_themself_or_changes_their_own_roles_but_may_rename_themself()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() =>
            app.Admin.UpdateUserAsync(admin, admin.User.Id, new UserDraft("admin", "Admin", admin.User.Assignments, IsActive: false)));
        var chef = await app.RoleAsync("chef-equipe");
        await Assert.ThrowsAsync<RuleViolationException>(() =>
            app.Admin.UpdateUserAsync(admin, admin.User.Id, new UserDraft("admin", "Admin", admin.User.Assignments.Append(TestApp.As(chef, TestApp.Team("Equipe A"))).ToList())));
        await app.Admin.UpdateUserAsync(admin, admin.User.Id, new UserDraft("admin", "Nouveau nom", admin.User.Assignments));
        Assert.Equal("Nouveau nom", (await app.Users.GetAsync(admin.User.Id))!.DisplayName);
    }

    // ---------- delegated managers ----------

    private static async Task<(TestApp App, Actor Admin, Actor Manager)> DelegatedAsync()
    {
        var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        // Responsable production of pâte courte: gives chef d'équipe and opérateur there.
        var manager = await app.UserAsync(admin, "resp.pc", "resp-production", TestApp.Sector(Sectors.PateCourte));
        return (app, admin, manager);
    }

    [Fact]
    public async Task A_delegated_manager_cannot_give_a_role_it_does_not_list_even_by_id()
    {
        var (app, admin, manager) = await DelegatedAsync();
        using var _ = app;
        foreach (var code in new[] { "resp-production", "direction", "resp-rh", "resp-maintenance" })
        {
            var role = await app.RoleAsync(code);
            await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.CreateUserAsync(manager,
                new UserDraft($"x.{code}", "X", new[] { TestApp.As(role, TestApp.Sector(Sectors.PateCourte) with { Team = "Equipe A" }) })));
        }
        var system = (await app.Roles.ListAsync()).Single(r => r.IsSystem);
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.CreateUserAsync(manager,
            new UserDraft("x.admin", "X", new[] { TestApp.As(system) })));
        Assert.Equal(2, await app.Users.CountAsync());
    }

    [Fact]
    public async Task A_delegated_manager_cannot_touch_an_administrator_nor_an_account_with_other_roles()
    {
        var (app, admin, manager) = await DelegatedAsync();
        using var _ = app;
        var operateur = await app.RoleAsync("operateur");
        var maintenance = await app.RoleAsync("resp-maintenance");
        var mixed = await app.UserAsync(admin, "mixte",
            TestApp.As(operateur, TestApp.Sector(Sectors.PateCourte) with { Team = "Equipe A" }),
            TestApp.As(maintenance, TestApp.Sector(Sectors.PateCourte) with { Team = "Equipe A" }));

        Assert.False(await app.Admin.CanManageAsync(manager, admin.User));
        Assert.False(await app.Admin.CanManageAsync(manager, mixed.User));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ResetPasswordAsync(manager, admin.User.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.UnlockAsync(manager, admin.User.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ResetPasswordAsync(manager, mixed.User.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.UpdateUserAsync(manager, mixed.User.Id,
            new UserDraft("mixte", "X", new[] { TestApp.As(operateur, TestApp.Sector(Sectors.PateCourte) with { Team = "Equipe A" }) })));
        // The admin's password still works: nothing was changed.
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
    }

    [Fact]
    public async Task A_delegated_manager_manages_accounts_inside_its_scope_and_audits_it()
    {
        var (app, admin, manager) = await DelegatedAsync();
        using var _ = app;
        var operateur = await app.RoleAsync("operateur");
        var scope = TestApp.Sector(Sectors.PateCourte) with { Team = "Equipe A" };
        await app.Admin.CreateUserAsync(manager, new UserDraft("op.pc", "Opérateur", new[] { TestApp.As(operateur, scope) }));
        var op = (await app.Users.GetByLoginAsync("op.pc"))!;
        Assert.True(await app.Admin.CanManageAsync(manager, op));
        await app.Admin.ResetPasswordAsync(manager, op.Id);
        await app.Admin.UpdateUserAsync(manager, op.Id, new UserDraft("op.pc", "Opérateur renommé", op.Assignments));
        // Moving the account out of the manager's scope is refused.
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.UpdateUserAsync(manager, op.Id,
            new UserDraft("op.pc", "X", new[] { TestApp.As(operateur, TestApp.Sector(Sectors.Couscous) with { Team = "Equipe A" }) })));
        var audit = await app.AuditAsync();
        Assert.Contains(audit, e => e.Action == AuditActions.UserCreated && e.UserLogin == "resp.pc" && e.Target == "op.pc");
        Assert.Contains(audit, e => e.Action == AuditActions.PasswordReset && e.UserLogin == "resp.pc");
    }

    [Fact]
    public async Task A_delegated_manager_cannot_create_roles_platforms_or_change_the_security_rules()
    {
        var (app, admin, manager) = await DelegatedAsync();
        using var _ = app;
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.CreateRoleAsync(manager, "Mon rôle", "", null));
        var chef = await app.RoleAsync("chef-equipe");
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.UpdateRoleAsync(manager, chef.Id,
            new RoleChange(chef.Name, "", true, PermissionSet.Full(), Array.Empty<int>())));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.DeleteRoleAsync(manager, chef.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.AddTemplatesAsync(manager));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.SavePolicyAsync(manager, new SecurityPolicy { MinPasswordLength = 8 }));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.CreatePlatformAsync(manager,
            new PlatformChange("Ligne PC", "", true, new[] { new PlatformMachine("PC01", Sectors.PateCourte) })));
        Assert.True((await app.RoleAsync("chef-equipe")).Permissions.SameAs(chef.Permissions));
    }

    [Fact]
    public async Task An_operator_has_no_administration_at_all()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var op = await app.UserAsync(admin, "op.b", "operateur");
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ListUsersAsync(op));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ListRolesAsync(op));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.GetPolicyAsync(op));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ListPlatformsAsync(op));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.CreateUserAsync(op, new UserDraft("x.y", "X", op.User.Assignments)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ResetPasswordAsync(op, admin.User.Id));
        Assert.Empty(await app.Admin.AssignableRolesAsync(op));
        Assert.False(await app.Admin.CanManageAsync(op, op.User));
    }

    [Fact]
    public async Task A_role_manager_who_is_not_administrator_cannot_reach_administrators()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync(templates: false);
        var rights = new PermissionSet(new[] { Perm.RolesGerer, Perm.ComptesGerer, Perm.ComptesDebloquer, Perm.EquipesMultiples });
        var managerRole = await app.Admin.CreateRoleAsync(admin, "Gestion des accès", "", null);
        await app.Admin.UpdateRoleAsync(admin, managerRole.Id, new RoleChange("Gestion des accès", "", true, rights, Array.Empty<int>()));
        var manager = await app.UserAsync(admin, "it.acces", TestApp.As((await app.Roles.GetAsync(managerRole.Id))!));

        Assert.DoesNotContain(await app.Admin.AssignableRolesAsync(manager), r => r.IsSystem);
        Assert.False(await app.Admin.CanManageAsync(manager, admin.User));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.ResetPasswordAsync(manager, admin.User.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => app.Admin.UpdateUserAsync(manager, admin.User.Id,
            new UserDraft("admin", "Pirate", admin.User.Assignments, IsActive: false)));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UpdateRoleAsync(manager, admin.Grants[0].Role.Id,
            new RoleChange("Administrateur", "", false, new PermissionSet(), Array.Empty<int>())));
    }

    // ---------- the last administrator ----------

    [Fact]
    public async Task The_only_role_that_administers_cannot_be_emptied_or_deactivated()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync(templates: false);
        var rights = new PermissionSet(new[] { Perm.RolesGerer, Perm.ComptesGerer, Perm.EquipesMultiples });
        var custom = await app.Admin.CreateRoleAsync(admin, "Admin site", "", null);
        await app.Admin.UpdateRoleAsync(admin, custom.Id, new RoleChange("Admin site", "", true, rights, Array.Empty<int>()));
        var second = await app.UserAsync(admin, "admin.site", TestApp.As((await app.Roles.GetAsync(custom.Id))!));

        // The built-in administrator leaves (account disabled in the database):
        // the custom role is now the only one that administers.
        var stored = (await app.Users.GetAsync(admin.User.Id))!;
        await app.Users.SetProfileAsync(stored.Id, stored.DisplayName, isActive: false);

        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UpdateRoleAsync(second, custom.Id,
            new RoleChange("Admin site", "", false, rights, Array.Empty<int>())));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UpdateRoleAsync(second, custom.Id,
            new RoleChange("Admin site", "", true, rights.With(Perm.RolesGerer, false), Array.Empty<int>())));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.UpdateRoleAsync(second, custom.Id,
            new RoleChange("Admin site", "", true, rights.With(Perm.ComptesGerer, false), Array.Empty<int>())));
    }

    // An administrator given for a limited time: once their dates pass, the
    // site must still have someone able to administer it. The check only
    // looks at today, so the permanent administrator can be disabled by a
    // temporary one, and the application is locked out the day after.
    [Fact]
    public async Task The_last_permanent_administrator_cannot_be_removed_by_a_temporary_one()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var system = admin.Grants[0].Role;
        var temp = await app.UserAsync(admin, "admin.interim", TestApp.As(system, to: app.Clock.Now.Date.AddDays(1)));
        await Assert.ThrowsAsync<RuleViolationException>(() =>
            app.Admin.UpdateUserAsync(temp, admin.User.Id, new UserDraft("admin", "Admin", admin.User.Assignments, IsActive: false)));
    }

    // Default policy: 0 = locked until an administrator unlocks. Five wrong
    // passwords typed by anyone at the sign-in of the only administrator
    // lock the site's administration for good (no other account can unlock).
    [Fact]
    public async Task Wrong_passwords_do_not_lock_the_last_administrator_for_good()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        for (var i = 0; i < 5; i++)
            await app.Auth.LoginAsync("admin", "Wrong2026password");
        app.Clock.Now = app.Clock.Now.AddHours(24);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
    }

    // A site that chose "locked until an administrator unlocks" (0) keeps that
    // rule for everybody else; an administrator's own lock is always timed.
    [Fact]
    public async Task With_unlock_by_an_administrator_the_administrators_own_lock_is_timed_and_others_stay_locked()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { LockoutMinutes = 0 });
        await app.UserAsync(admin, "chef.b", "chef-equipe");
        for (var i = 0; i < 5; i++)
        {
            await app.Auth.LoginAsync("admin", "Wrong2026password");
            await app.Auth.LoginAsync("chef.b", "Wrong2026password");
        }
        Assert.Equal(LoginStatus.Locked, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
        app.Clock.Now = app.Clock.Now.AddMinutes(SecurityPolicy.AdminLockoutMinutes);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
        app.Clock.Now = app.Clock.Now.AddDays(30);
        Assert.Equal(LoginStatus.Locked, (await app.Auth.LoginAsync("chef.b", "Password2026x")).Status);
    }

    // A second permanent administrator: the first one can then be disabled.
    [Fact]
    public async Task A_permanent_administrator_can_be_disabled_while_another_permanent_one_remains()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var system = admin.Grants[0].Role;
        var second = await app.UserAsync(admin, "admin.deux", TestApp.As(system));
        await app.Admin.UpdateUserAsync(second, admin.User.Id, new UserDraft("admin", "Admin", admin.User.Assignments, IsActive: false));
        Assert.False((await app.Users.GetAsync(admin.User.Id))!.IsActive);
    }

    // ---------- platforms ----------

    [Fact]
    public async Task Platforms_are_validated_deduplicated_and_sorted()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreatePlatformAsync(admin, new PlatformChange("ab", "", true, new[] { new PlatformMachine("PC01", Sectors.PateCourte) })));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreatePlatformAsync(admin, new PlatformChange("Vide", "", true, Array.Empty<PlatformMachine>())));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreatePlatformAsync(admin, new PlatformChange("Blancs", "", true, new[] { new PlatformMachine("  ", Sectors.PateCourte) })));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreatePlatformAsync(admin, new PlatformChange("Secteur inconnu", "", true, new[] { new PlatformMachine("X1", "Biscuits") })));

        var p = await app.Admin.CreatePlatformAsync(admin, new PlatformChange("  Ligne PC  ", " desc ", true, new[]
        {
            new PlatformMachine("PC02", Sectors.PateCourte), new PlatformMachine(" PC01 ", Sectors.PateCourte), new PlatformMachine("pc02", Sectors.PateCourte),
        }));
        Assert.Equal("Ligne PC", p.Name);
        Assert.Equal(new[] { "PC01", "PC02" }, p.Machines.Select(m => m.MachineId));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.CreatePlatformAsync(admin, new PlatformChange("LIGNE pc", "", true, new[] { new PlatformMachine("PC01", Sectors.PateCourte) })));
        var stored = Assert.Single(await app.Platforms.ListAsync());
        Assert.Equal(2, stored.Machines.Count);
    }

    // ---------- security rules ----------

    [Fact]
    public async Task An_out_of_range_policy_is_refused_and_nothing_is_stored()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.SavePolicyAsync(admin, new SecurityPolicy { MinPasswordLength = 4 }));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Admin.SavePolicyAsync(admin, new SecurityPolicy { MaxFailedAttempts = 1000 }));
        Assert.Equal(10, (await app.Admin.GetPolicyAsync(admin)).MinPasswordLength);
        Assert.DoesNotContain(await app.AuditAsync(), e => e.Action == AuditActions.PolicyUpdated);
    }

    [Fact]
    public async Task A_saved_policy_is_audited_with_before_and_after()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { MinPasswordLength = 14, LockoutMinutes = 30 });
        var entry = Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.PolicyUpdated);
        Assert.Contains("≥ 10", entry.OldValue);
        Assert.Contains("≥ 14", entry.NewValue);
        Assert.Contains("30 min", entry.NewValue);
        Assert.Equal(14, (await app.Auth.GetPolicyAsync()).MinPasswordLength);
    }
}
