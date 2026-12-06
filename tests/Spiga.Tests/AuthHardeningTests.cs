using Spiga.Core.Audit;
using Spiga.Core.Security;

namespace Spiga.Tests;

// Sign-in, lockout, password change and session resumption: the negative
// paths and the limits around the rules SecurityTests already covers.
public class AuthHardeningTests
{
    // ---------- sign-in ----------

    [Theory]
    [InlineData("admin")]
    [InlineData("ADMIN")]
    [InlineData("  admin  ")]
    [InlineData("Admin")]
    public async Task Login_is_case_insensitive_and_trimmed(string typed)
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        var result = await app.Auth.LoginAsync(typed, TestApp.AdminPassword);
        Assert.Equal(LoginStatus.Success, result.Status);
        Assert.Equal("admin", result.Actor!.Login);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "x")]
    [InlineData("admin", null)]
    [InlineData("admin", "")]
    [InlineData(null, TestApp.AdminPassword)]
    public async Task Missing_login_or_password_is_a_plain_refusal_not_an_error(string? login, string? password)
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        var result = await app.Auth.LoginAsync(login!, password!);
        Assert.Equal(LoginStatus.InvalidCredentials, result.Status);
        Assert.Null(result.Actor);
        Assert.Equal("Identifiant ou mot de passe incorrect.", result.Message);
    }

    [Theory]
    [InlineData("admin' --")]
    [InlineData("admin' OR '1'='1")]
    [InlineData("'; DROP TABLE Users; --")]
    [InlineData("admin\0")]
    [InlineData("%")]
    [InlineData("_dmin")]
    public async Task Sql_and_wildcards_in_the_login_match_nothing(string login)
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        var result = await app.Auth.LoginAsync(login, TestApp.AdminPassword);
        Assert.Equal(LoginStatus.InvalidCredentials, result.Status);
        // The table is still there and the account still signs in.
        Assert.Equal(1, await app.Users.CountAsync());
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
    }

    [Fact]
    public async Task Password_is_case_and_space_sensitive()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        foreach (var wrong in new[] { TestApp.AdminPassword.ToUpperInvariant(), TestApp.AdminPassword + " ", " " + TestApp.AdminPassword, TestApp.AdminPassword[..^1] })
            Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync("admin", wrong)).Status);
    }

    [Fact]
    public async Task Every_sign_in_outcome_is_audited_with_the_workstation()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        await app.Auth.LoginAsync("ghost", "Whatever2026x");
        await app.Auth.LoginAsync("admin", "Wrong2026password");
        await app.Auth.LoginAsync("admin", TestApp.AdminPassword);

        var audit = await app.AuditAsync();
        Assert.Contains(audit, e => e.Action == AuditActions.LoginFailed && e.Target == "ghost" && e.Details == "Identifiant inconnu.");
        Assert.Contains(audit, e => e.Action == AuditActions.LoginFailed && e.Target == "admin" && e.Details == "Mot de passe incorrect.");
        Assert.Contains(audit, e => e.Action == AuditActions.LoginOk && e.Target == "admin");
        Assert.All(audit, e => Assert.Equal("TEST-PC", e.Workstation));
        // Never the password typed.
        Assert.DoesNotContain(audit, e => (e.Details + e.OldValue + e.NewValue).Contains("Wrong2026password") || (e.Details + e.NewValue).Contains(TestApp.AdminPassword));
    }

    [Fact]
    public async Task An_empty_login_is_audited_as_empty_not_as_blank()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        await app.Auth.LoginAsync("", "x");
        Assert.Contains(await app.AuditAsync(), e => e.Action == AuditActions.LoginFailed && e.UserLogin == "(vide)");
    }

    [Fact]
    public async Task A_successful_sign_in_clears_the_failure_counter()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        for (var i = 0; i < 4; i++)
            await app.Auth.LoginAsync("admin", "Wrong2026password");
        Assert.Equal(4, (await app.Users.GetByLoginAsync("admin"))!.FailedAttempts);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
        Assert.Equal(0, (await app.Users.GetByLoginAsync("admin"))!.FailedAttempts);
        // Four more failures: still not locked (the count started again).
        for (var i = 0; i < 4; i++)
            await app.Auth.LoginAsync("admin", "Wrong2026password");
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
    }

    [Fact]
    public async Task A_timed_lockout_ends_by_itself_at_the_minute_set()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { LockoutMinutes = 15, MaxFailedAttempts = 3 });
        var user = await app.UserAsync(admin, "chef.b", "chef-equipe");

        for (var i = 0; i < 3; i++)
            await app.Auth.LoginAsync("chef.b", "Wrong2026password");
        var locked = await app.Auth.LoginAsync("chef.b", "Password2026x");
        Assert.Equal(LoginStatus.Locked, locked.Status);
        Assert.Contains("10:15", locked.Message);

        app.Clock.Now = app.Clock.Now.AddMinutes(14).AddSeconds(59);
        Assert.Equal(LoginStatus.Locked, (await app.Auth.LoginAsync("chef.b", "Password2026x")).Status);
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("chef.b", "Password2026x")).Status);
        Assert.Null((await app.Users.GetAsync(user.User.Id))!.LockedUntil);
    }

    [Fact]
    public async Task Wrong_passwords_while_locked_do_not_extend_the_lock()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { LockoutMinutes = 10, MaxFailedAttempts = 3 });
        await app.UserAsync(admin, "chef.b", "chef-equipe");
        for (var i = 0; i < 3; i++)
            await app.Auth.LoginAsync("chef.b", "Wrong2026password");
        var until = (await app.Users.GetByLoginAsync("chef.b"))!.LockedUntil;

        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        for (var i = 0; i < 10; i++)
            Assert.Equal(LoginStatus.Locked, (await app.Auth.LoginAsync("chef.b", "Wrong2026password")).Status);
        Assert.Equal(until, (await app.Users.GetByLoginAsync("chef.b"))!.LockedUntil);
    }

    [Fact]
    public async Task A_disabled_account_is_told_so_only_with_the_right_password()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var user = await app.UserAsync(admin, "chef.b", "chef-equipe");
        await app.Admin.UpdateUserAsync(admin, user.User.Id, new UserDraft("chef.b", "chef.b", user.User.Assignments, IsActive: false));

        // Wrong password: the generic answer (no way to probe which accounts are disabled).
        Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync("chef.b", "Wrong2026password")).Status);
        Assert.Equal(LoginStatus.Disabled, (await app.Auth.LoginAsync("chef.b", "Password2026x")).Status);
    }

    [Fact]
    public async Task An_account_whose_only_role_was_deactivated_is_refused_at_sign_in()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.UserAsync(admin, "chef.b", "chef-equipe");
        var role = await app.RoleAsync("chef-equipe");
        await app.Admin.UpdateRoleAsync(admin, role.Id, new RoleChange(role.Name, role.Description, false, role.Permissions, role.AssignableRoleIds));

        var result = await app.Auth.LoginAsync("chef.b", "Password2026x");
        Assert.Equal(LoginStatus.NoRole, result.Status);
        Assert.Contains(await app.AuditAsync(), e => e.Action == AuditActions.LoginRefused && e.Details == "Aucun rôle actif.");
    }

    [Fact]
    public async Task An_assignment_starting_tomorrow_gives_nothing_today()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var role = await app.RoleAsync("chef-equipe");
        var temporary = await app.Admin.CreateUserAsync(admin, new UserDraft("interim", "Intérimaire",
            new[] { TestApp.As(role, from: app.Clock.Now.Date.AddDays(1)) }));
        Assert.Equal(LoginStatus.NoRole, (await app.Auth.LoginAsync("interim", temporary)).Status);
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("interim", temporary)).Status);
    }

    // ---------- password change ----------

    [Fact]
    public async Task Password_change_checks_the_current_password_the_policy_and_reuse()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();

        var wrong = await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.ChangePasswordAsync(admin, "nope", "Another2026pass"));
        Assert.Contains("actuel est incorrect", wrong.Message);
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "short1"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "onlyletterslong"));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "12345678901234"));
        var same = await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, TestApp.AdminPassword));
        Assert.Contains("différent", same.Message);

        await app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "Another2026pass");
        Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", "Another2026pass")).Status);
        Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.PasswordChanged);
    }

    [Fact]
    public async Task A_longer_minimum_length_applies_at_the_next_change_not_to_the_current_password()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { MinPasswordLength = 20 });
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", TestApp.AdminPassword)).Status);
        var error = await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "Another2026pass"));
        Assert.Contains("20 caractères", error.Message);
        await app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "Another2026passphrase");
    }

    [Fact]
    public async Task Long_and_unicode_passwords_are_accepted_and_checked_exactly()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var unicode = "Pâtes-Spiga-2026-éèàç-مرحبا-😀";
        await app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, unicode);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", unicode)).Status);
        // The same text in another Unicode normal form is another password.
        Assert.Equal(LoginStatus.InvalidCredentials,
            (await app.Auth.LoginAsync("admin", unicode.Normalize(System.Text.NormalizationForm.FormD))).Status);

        var admin2 = (await app.Auth.LoginAsync("admin", unicode)).Actor!;
        var longOne = new string('a', 500) + "1";
        await app.Auth.ChangePasswordAsync(admin2, unicode, longOne);
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync("admin", longOne)).Status);
    }

    [Fact]
    public async Task A_reset_by_an_administrator_forces_a_change_and_lifts_the_lock()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var user = await app.UserAsync(admin, "chef.b", "chef-equipe");
        for (var i = 0; i < 5; i++)
            await app.Auth.LoginAsync("chef.b", "Wrong2026password");
        Assert.True((await app.Users.GetAsync(user.User.Id))!.IsLocked(app.Clock.Now));

        var temporary = await app.Admin.ResetPasswordAsync(admin, user.User.Id);
        var result = await app.Auth.LoginAsync("chef.b", temporary);
        Assert.Equal(LoginStatus.Success, result.Status);
        Assert.True(result.MustChangePassword);
        Assert.Equal(LoginStatus.InvalidCredentials, (await app.Auth.LoginAsync("chef.b", "Password2026x")).Status);
    }

    // ---------- session resumption ----------

    [Fact]
    public async Task A_stored_session_resumes_up_to_the_timeout_and_not_a_second_later()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var last = app.Clock.Now;
        app.Clock.Now = last.AddMinutes(15).AddSeconds(-1);
        Assert.NotNull(await app.Auth.ResumeAsync(admin.User.Id, last));
        app.Clock.Now = last.AddMinutes(15);
        Assert.Null(await app.Auth.ResumeAsync(admin.User.Id, last));
    }

    [Fact]
    public async Task Without_inactivity_lock_a_stored_session_still_ends_after_twelve_hours()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Admin.SavePolicyAsync(admin, new SecurityPolicy { SessionTimeoutMinutes = 0 });
        var last = app.Clock.Now;
        app.Clock.Now = last.AddHours(11);
        Assert.NotNull(await app.Auth.ResumeAsync(admin.User.Id, last));
        app.Clock.Now = last.AddHours(12);
        Assert.Null(await app.Auth.ResumeAsync(admin.User.Id, last));
    }

    [Fact]
    public async Task A_session_is_not_resumed_for_a_locked_disabled_unknown_or_temporary_account()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var user = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var now = app.Clock.Now;

        Assert.Null(await app.Auth.ResumeAsync(9999, now));

        await app.Admin.ResetPasswordAsync(admin, user.User.Id);
        Assert.Null(await app.Auth.ResumeAsync(user.User.Id, now));

        var other = await app.UserAsync(admin, "chef.c", "chef-equipe");
        for (var i = 0; i < 5; i++)
            await app.Auth.LoginAsync("chef.c", "Wrong2026password");
        Assert.Null(await app.Auth.ResumeAsync(other.User.Id, now));
        Assert.Null(await app.Auth.RefreshAsync(other));
    }

    // A tab's stored LastActivity is encrypted by ASP.NET Data Protection, but
    // a value in the future (clock moved back on the server, or a forged
    // value) must not keep a session open for ever.
    [Fact]
    public async Task A_last_activity_in_the_future_does_not_resume_the_session()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        Assert.Null(await app.Auth.ResumeAsync(admin.User.Id, app.Clock.Now.AddYears(5)));
        Assert.Null(await app.Auth.ResumeAsync(admin.User.Id, app.Clock.Now.AddMinutes(3)));
    }

    // A server clock adjusted by a few seconds must not sign everybody out.
    [Fact]
    public async Task A_last_activity_a_moment_ahead_of_the_clock_still_resumes()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        Assert.NotNull(await app.Auth.ResumeAsync(admin.User.Id, app.Clock.Now.AddMinutes(1)));
    }

    // ---------- remembered TV ----------

    [Fact]
    public async Task A_forged_or_empty_device_stamp_opens_nothing()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var stamp = AuthService.DeviceStamp(admin.User);
        Assert.NotNull(await app.Auth.ResumeDeviceAsync(admin.User.Id, stamp));
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, ""));
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, null!));
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, stamp.ToLowerInvariant()));
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, stamp[..^1] + (stamp[^1] == 'A' ? 'B' : 'A')));
        // Another account's stamp does not open this one.
        var other = await app.UserAsync(admin, "ecran", "ecran-tv");
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, AuthService.DeviceStamp(other.User)));
    }

    [Fact]
    public void Device_stamps_differ_per_account_and_per_password()
    {
        var a = new AppUser { Id = 1, PasswordHash = PasswordHasher.Hash("Password2026x") };
        var b = new AppUser { Id = 2, PasswordHash = a.PasswordHash };
        var c = new AppUser { Id = 1, PasswordHash = PasswordHasher.Hash("Password2026x") };
        Assert.Equal(32, AuthService.DeviceStamp(a).Length);
        Assert.NotEqual(AuthService.DeviceStamp(a), AuthService.DeviceStamp(b));
        Assert.NotEqual(AuthService.DeviceStamp(a), AuthService.DeviceStamp(c));
        Assert.Equal(AuthService.DeviceStamp(a), AuthService.DeviceStamp(a));
    }

    [Fact]
    public async Task Disabling_the_tv_account_ends_its_remembered_devices()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var tv = await app.UserAsync(admin, "ecran", "ecran-tv");
        var stamp = AuthService.DeviceStamp((await app.Users.GetAsync(tv.User.Id))!);
        Assert.NotNull(await app.Auth.ResumeDeviceAsync(tv.User.Id, stamp));
        await app.Admin.UpdateUserAsync(admin, tv.User.Id, new UserDraft("ecran", "ecran", tv.User.Assignments, IsActive: false));
        Assert.Null(await app.Auth.ResumeDeviceAsync(tv.User.Id, stamp));
    }

    // ---------- theme ----------

    [Theory]
    [InlineData("dark", "dark")]
    [InlineData("light", "light")]
    [InlineData("DARK", "light")]
    [InlineData("<script>", "light")]
    [InlineData("", "light")]
    public async Task Only_known_themes_are_stored(string asked, string stored)
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.Auth.SetThemeAsync(admin, asked);
        Assert.Equal(stored, (await app.Users.GetAsync(admin.User.Id))!.Theme);
    }

    // ---------- first setup ----------

    [Fact]
    public async Task First_setup_validates_its_fields_and_leaves_nothing_when_refused()
    {
        using var app = new TestApp();
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.CreateFirstAdminAsync("a", "Admin", TestApp.AdminPassword));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.CreateFirstAdminAsync("admin", "  ", TestApp.AdminPassword));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.Auth.CreateFirstAdminAsync("admin", "Admin", "letters-only-password"));
        Assert.True(await app.Auth.NeedsSetupAsync());
        Assert.Empty(await app.AuditAsync());
    }

    // Two browsers on the setup page of a new site, submitted together: one
    // administrator only. The check and the insert are separate statements.
    [Fact]
    public async Task Concurrent_first_setups_create_a_single_administrator()
    {
        using var app = new TestApp();
        var attempts = Enumerable.Range(1, 8).Select(i => Task.Run(async () =>
        {
            try { await app.Auth.CreateFirstAdminAsync($"admin{i}", $"Admin {i}", TestApp.AdminPassword); return true; }
            catch (RuleViolationException) { return false; }
        })).ToList();
        await Task.WhenAll(attempts);
        Assert.Equal(1, await app.Users.CountAsync());
    }
}
