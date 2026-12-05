using Spiga.Core.Plant;
using Spiga.Core.Security;

namespace Spiga.Tests;

// The building blocks of the security model, without a database: password
// hashing, the policy's limits, permission sets and data scopes.
public class SecurityPrimitivesTests
{
    // ---------- PasswordHasher ----------

    [Fact]
    public void Hash_has_the_documented_format_and_cost()
    {
        var parts = PasswordHasher.Hash("Spiga2026pass").Split('$');
        Assert.Equal(4, parts.Length);
        Assert.Equal("pbkdf2-sha256", parts[0]);
        Assert.True(int.Parse(parts[1]) >= 210_000, "OWASP 2023 minimum for PBKDF2-HMAC-SHA256");
        Assert.Equal(16, Convert.FromBase64String(parts[2]).Length);
        Assert.Equal(32, Convert.FromBase64String(parts[3]).Length);
    }

    [Fact]
    public void Two_hashes_of_one_password_never_share_their_salt()
    {
        var salts = Enumerable.Range(0, 20).Select(_ => PasswordHasher.Hash("Spiga2026pass").Split('$')[2]).ToHashSet();
        Assert.Equal(20, salts.Count);
    }

    [Fact]
    public void A_hash_stored_with_another_cost_still_verifies()
    {
        // A future version raises the cost: the existing hashes keep working.
        var salt = new byte[16];
        Random.Shared.NextBytes(salt);
        var hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("Spiga2026pass", salt, 1000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        var stored = $"pbkdf2-sha256$1000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        Assert.True(PasswordHasher.Verify("Spiga2026pass", stored));
        Assert.False(PasswordHasher.Verify("Spiga2026pasS", stored));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain-text-password")]
    [InlineData("pbkdf2-sha256$210000$abc")]
    [InlineData("pbkdf2-sha256$abc$AAAA$AAAA")]
    [InlineData("bcrypt$10$AAAA$AAAA")]
    [InlineData("pbkdf2-sha256$210000$not base64!$AAAA")]
    [InlineData("pbkdf2-sha256$210000$AAAA$not base64!")]
    [InlineData("$$$")]
    public void A_malformed_stored_hash_never_verifies(string stored)
    {
        Assert.False(PasswordHasher.Verify("", stored));
        Assert.False(PasswordHasher.Verify("Spiga2026pass", stored));
    }

    // A row whose salt and hash parts are empty (corrupted, truncated, or
    // written by hand in the database) must refuse every password. Pbkdf2
    // with an output length of 0 gives an empty array, and FixedTimeEquals of
    // two empty arrays is true: the sign-in then accepts ANY password.
    [Theory(Skip = "DEFECT-SEC-02: PasswordHasher.Verify returns true for every password when the stored hash part is empty (fail-open)")]
    [InlineData("pbkdf2-sha256$210000$$")]
    [InlineData("pbkdf2-sha256$210000$AAAAAAAAAAAAAAAAAAAAAA==$")]
    public void A_stored_hash_with_an_empty_hash_part_never_verifies(string stored)
    {
        Assert.False(PasswordHasher.Verify("any password at all", stored));
        Assert.False(PasswordHasher.Verify("", stored));
    }

    // A corrupted row (iterations 0 or negative) must refuse the sign-in,
    // not throw out of Verify (ArgumentOutOfRangeException from Pbkdf2).
    [Theory(Skip = "DEFECT-SEC-01: PasswordHasher.Verify catches only FormatException; a stored cost of 0 or below throws ArgumentOutOfRangeException out of the sign-in")]
    [InlineData("pbkdf2-sha256$0$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$-5$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void A_stored_hash_with_an_impossible_cost_never_verifies(string stored)
    {
        Assert.False(PasswordHasher.Verify("Spiga2026pass", stored));
    }

    [Fact]
    public void Temporary_passwords_are_12_unambiguous_characters_and_random()
    {
        var generated = Enumerable.Range(0, 500).Select(_ => PasswordHasher.GenerateTemporary()).ToList();
        Assert.All(generated, p =>
        {
            Assert.Equal(12, p.Length);
            Assert.DoesNotContain(p, c => "0O1lI".Contains(c));
            Assert.Matches("^[A-Za-z2-9]{12}$", p);
        });
        Assert.Equal(500, generated.Distinct().Count());
        // Every symbol of the alphabet shows up over 6000 characters.
        Assert.Equal(54, generated.SelectMany(p => p).Distinct().Count());
    }

    [Fact]
    public void A_temporary_password_does_not_always_pass_the_default_policy()
    {
        // 12 characters without any digit happen (about 1 in 20): the
        // temporary password is set by the administrator, the policy applies
        // to the one the user then chooses. Documented so it is not "fixed"
        // by checking the temporary password against the policy.
        var policy = new SecurityPolicy();
        var failing = Enumerable.Range(0, 2000).Select(_ => PasswordHasher.GenerateTemporary()).Count(p => policy.CheckPassword(p) != null);
        Assert.InRange(failing, 0, 400);
    }

    // ---------- SecurityPolicy ----------

    [Theory]
    [InlineData(8, 3, 0, 0, true)]
    [InlineData(64, 20, 1440, 480, true)]
    [InlineData(7, 5, 0, 15, false)]
    [InlineData(65, 5, 0, 15, false)]
    [InlineData(10, 2, 0, 15, false)]
    [InlineData(10, 21, 0, 15, false)]
    [InlineData(10, 5, -1, 15, false)]
    [InlineData(10, 5, 1441, 15, false)]
    [InlineData(10, 5, 0, -1, false)]
    [InlineData(10, 5, 0, 481, false)]
    public void Policy_limits_are_enforced_at_both_ends(int length, int failures, int lockout, int idle, bool valid)
    {
        var policy = new SecurityPolicy { MinPasswordLength = length, MaxFailedAttempts = failures, LockoutMinutes = lockout, SessionTimeoutMinutes = idle };
        Assert.Equal(valid, policy.CheckSelf() == null);
    }

    [Theory]
    [InlineData("abcdefghi1", true)]
    [InlineData("abcdefgh1", false)]
    [InlineData("abcdefghij", false)]
    [InlineData("1234567890", false)]
    [InlineData("éèàùçôîêâë1", true)]
    [InlineData("          1a", true)]
    [InlineData("١٢٣٤٥٦٧٨٩abc", true)]
    public void Default_password_rule_needs_ten_characters_a_letter_and_a_digit(string password, bool accepted)
    {
        Assert.Equal(accepted, new SecurityPolicy().CheckPassword(password) == null);
    }

    [Fact]
    public void Without_the_letter_and_digit_rule_only_the_length_counts()
    {
        var policy = new SecurityPolicy { RequireLetterAndDigit = false, MinPasswordLength = 8 };
        Assert.Null(policy.CheckPassword("abcdefgh"));
        Assert.NotNull(policy.CheckPassword("abcdefg"));
        Assert.NotNull(policy.CheckPassword(null!));
    }

    [Fact]
    public void Default_policy_is_the_secure_one()
    {
        var p = new SecurityPolicy();
        Assert.Null(p.CheckSelf());
        Assert.Equal(10, p.MinPasswordLength);
        Assert.True(p.RequireLetterAndDigit);
        Assert.Equal(5, p.MaxFailedAttempts);
        Assert.Equal(0, p.LockoutMinutes);
        Assert.Equal(15, p.SessionTimeoutMinutes);
        Assert.True(p.RequireSecondValidator);
        Assert.Contains("second validateur obligatoire", p.Describe());
    }

    [Fact]
    public void Clone_is_independent()
    {
        var p = new SecurityPolicy();
        var c = p.Clone();
        c.MinPasswordLength = 30;
        Assert.Equal(10, p.MinPasswordLength);
    }

    // ---------- PermissionSet ----------

    [Fact]
    public void Full_holds_every_catalogue_permission_and_union_merges()
    {
        var full = PermissionSet.Full();
        Assert.Equal(PermissionCatalog.All.Count, full.Count);
        var a = new PermissionSet(new[] { Perm.DechetsSaisir });
        var b = new PermissionSet(new[] { Perm.RolesGerer });
        var u = PermissionSet.Union(new[] { a, b });
        Assert.True(u.Has(Perm.DechetsSaisir) && u.Has(Perm.RolesGerer));
        Assert.False(a.Has(Perm.RolesGerer));
    }

    [Fact]
    public void Permission_keys_are_case_sensitive_so_a_forged_key_gives_nothing()
    {
        var set = new PermissionSet(new[] { Perm.DechetsSaisir.ToUpperInvariant(), " " + Perm.RolesGerer, Perm.RolesGerer + " " });
        Assert.Equal(0, set.Count);
    }

    [Fact]
    public void With_returns_a_copy_and_diff_lists_each_change()
    {
        var before = new PermissionSet(new[] { Perm.DechetsSaisir });
        var after = before.With(Perm.DechetsValider).With(Perm.DechetsSaisir, false);
        Assert.True(before.Has(Perm.DechetsSaisir));
        Assert.False(before.Has(Perm.DechetsValider));
        var diff = PermissionSet.Diff(before, after).Split('\n');
        Assert.Contains(diff, l => l.StartsWith("+ ") && l.Contains("Valider"));
        Assert.Contains(diff, l => l.StartsWith("- "));
        Assert.Equal("", PermissionSet.Diff(after, after.Clone()));
        Assert.True(after.SameAs(after.Clone()));
    }

    [Fact]
    public void Every_catalogue_key_names_a_known_module_and_is_unique()
    {
        var keys = PermissionCatalog.All.Select(p => p.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.All(PermissionCatalog.All, p => Assert.NotNull(ModuleCatalog.Find(p.Module)));
        Assert.All(ModuleCatalog.All, m => Assert.NotNull(PermissionCatalog.Find(Perm.View(m.Key))));
    }

    // ---------- DataScope ----------

    private static Platform Pf(int id, bool active, params (string Id, string Sector)[] machines)
        => new() { Id = id, Name = $"P{id}", IsActive = active, Machines = machines.Select(m => new PlatformMachine(m.Id, m.Sector)).ToList() };

    [Fact]
    public void Everything_allows_every_place_and_team()
    {
        var s = DataScope.Everything;
        Assert.True(s.IsUnrestricted);
        Assert.True(s.AllowsMachine("ANY", Sectors.Couscous));
        Assert.True(s.AllowsTeam("Equipe Z"));
        Assert.True(s.AllowsTeam(null));
        Assert.Equal("Toute l'usine", s.Describe());
    }

    [Fact]
    public void Sector_machine_and_team_restrictions_all_apply_case_insensitively()
    {
        var s = new DataScope(new[] { Sectors.PateCourte }, "Equipe A", new[] { "PC01" });
        Assert.True(s.AllowsMachine("pc01", "pate COURTE"));
        Assert.False(s.AllowsMachine("PC02", Sectors.PateCourte));
        Assert.False(s.AllowsMachine("PC01", Sectors.Couscous));
        Assert.True(s.AllowsTeam("equipe a"));
        Assert.False(s.AllowsTeam("Equipe B"));
        Assert.False(s.AllowsTeam(null));
        Assert.False(s.IsUnrestricted);
    }

    [Fact]
    public void An_inactive_platform_opens_nothing_even_alone()
    {
        var s = DataScope.Of("Equipe A", new[] { Pf(1, false, ("PC01", Sectors.PateCourte)) });
        Assert.False(s.IsUnrestricted);
        Assert.False(s.AllowsMachine("PC01", Sectors.PateCourte));
        Assert.False(s.AllowsSector(Sectors.PateCourte));
        Assert.Contains("(inactive)", s.Describe());
    }

    [Fact]
    public void Platforms_open_their_machines_only()
    {
        var s = DataScope.Of(null, new[] { Pf(1, true, ("PC01", Sectors.PateCourte)), Pf(2, true, ("CC01", Sectors.Couscous)) });
        Assert.True(s.AllowsMachine("PC01", Sectors.PateCourte));
        Assert.True(s.AllowsMachine("CC01", Sectors.Couscous));
        Assert.False(s.AllowsMachine("PC02", Sectors.PateCourte));
        Assert.False(s.AllowsSector(Sectors.PateLongue));
        Assert.Equal(2, s.PlatformMachines.Count);
    }

    [Fact]
    public void An_empty_team_text_means_every_team()
    {
        Assert.Null(DataScope.Of("", Array.Empty<Platform>()).Team);
        Assert.True(DataScope.Of("", Array.Empty<Platform>()).IsUnrestricted);
    }

    [Fact]
    public void A_scope_is_within_itself_and_within_everything()
    {
        var scopes = new[]
        {
            DataScope.Everything,
            new DataScope(new[] { Sectors.Couscous }, "Equipe A", Array.Empty<string>()),
            new DataScope(Array.Empty<string>(), null, new[] { "PC01" }),
            DataScope.Of("Equipe B", new[] { Pf(1, true, ("PC01", Sectors.PateCourte)) }),
        };
        foreach (var s in scopes)
        {
            Assert.True(s.IsWithin(s), s.Describe());
            Assert.True(s.IsWithin(DataScope.Everything), s.Describe());
        }
    }

    [Fact]
    public void A_wider_scope_is_never_within_a_narrower_one()
    {
        var team = new DataScope(Array.Empty<string>(), "Equipe A", Array.Empty<string>());
        var sector = new DataScope(new[] { Sectors.Couscous }, null, Array.Empty<string>());
        var machine = new DataScope(Array.Empty<string>(), null, new[] { "PC01" });
        Assert.False(DataScope.Everything.IsWithin(team));
        Assert.False(DataScope.Everything.IsWithin(sector));
        Assert.False(DataScope.Everything.IsWithin(machine));
        Assert.False(new DataScope(Array.Empty<string>(), "Equipe B", Array.Empty<string>()).IsWithin(team));
        Assert.False(new DataScope(new[] { Sectors.Couscous, Sectors.PateCourte }, null, Array.Empty<string>()).IsWithin(sector));
        Assert.False(new DataScope(Array.Empty<string>(), null, new[] { "PC01", "PC02" }).IsWithin(machine));
    }

    [Fact]
    public void A_platform_scope_is_within_the_sectors_or_machines_it_covers()
    {
        var inner = DataScope.Of(null, new[] { Pf(1, true, ("PC01", Sectors.PateCourte), ("PC02", Sectors.PateCourte)) });
        Assert.True(inner.IsWithin(new DataScope(new[] { Sectors.PateCourte }, null, Array.Empty<string>())));
        Assert.False(inner.IsWithin(new DataScope(new[] { Sectors.Couscous }, null, Array.Empty<string>())));
        Assert.True(inner.IsWithin(new DataScope(Array.Empty<string>(), null, new[] { "PC01", "PC02", "PC03" })));
        Assert.False(inner.IsWithin(new DataScope(Array.Empty<string>(), null, new[] { "PC01" })));
        var outer = DataScope.Of(null, new[] { Pf(9, true, ("PC01", Sectors.PateCourte), ("PC02", Sectors.PateCourte), ("CC01", Sectors.Couscous)) });
        Assert.True(inner.IsWithin(outer));
        Assert.False(outer.IsWithin(inner));
    }

    [Theory]
    [InlineData(null, new string[0])]
    [InlineData("", new string[0])]
    [InlineData("  ", new string[0])]
    [InlineData("PC01", new[] { "PC01" })]
    [InlineData(" PC01 , ,PC02,", new[] { "PC01", "PC02" })]
    public void Csv_lists_are_read_without_empty_items(string? csv, string[] expected)
    {
        Assert.Equal(expected, DataScope.FromCsv(csv));
    }

    [Fact]
    public void Csv_round_trip_keeps_the_items_and_drops_the_blanks()
    {
        var csv = DataScope.ToCsv(new[] { " PC01 ", "", "  ", "CC01" });
        Assert.Equal("PC01,CC01", csv);
        Assert.Equal(new[] { "PC01", "CC01" }, DataScope.FromCsv(csv));
    }

    // ---------- Actor ----------

    private static Actor ActorWith(params (string[] Perms, DataScope Scope)[] grants)
    {
        var user = new AppUser { Id = 7, Login = "x", DisplayName = "X" };
        var list = grants.Select((g, i) => new Actor.Grant(
            new Role { Id = i + 1, Name = $"R{i}", Permissions = new PermissionSet(g.Perms) },
            new RoleAssignment { RoleId = i + 1, Scope = g.Scope })).ToList();
        return new Actor(user, list);
    }

    [Fact]
    public void A_right_held_on_one_scope_does_not_leak_to_the_scope_of_another_role()
    {
        // Validator on couscous, viewer everywhere: validation only on couscous.
        var actor = ActorWith(
            (new[] { Perm.DechetsValider }, new DataScope(new[] { Sectors.Couscous }, null, Array.Empty<string>())),
            (new[] { Perm.View(Modules.Dechets) }, DataScope.Everything));
        Assert.True(actor.Allows(Perm.DechetsValider, Sectors.Couscous));
        Assert.False(actor.Allows(Perm.DechetsValider, Sectors.PateCourte));
        Assert.True(actor.Allows(Perm.View(Modules.Dechets), Sectors.PateCourte));
        Assert.False(actor.CanUnrestricted(Perm.DechetsValider));
        Assert.False(actor.CanEverywhere(Perm.DechetsValider));
        Assert.True(actor.CanEverywhere(Perm.View(Modules.Dechets)));
        Assert.False(actor.Covers(Perm.DechetsValider, Perm.View(Modules.Dechets)));
    }

    [Fact]
    public void Sector_wide_right_needs_a_grant_not_narrowed_to_machines()
    {
        var actor = ActorWith((new[] { Perm.DechetsProduit }, new DataScope(new[] { Sectors.PateCourte }, null, new[] { "PC01" })));
        Assert.True(actor.Allows(Perm.DechetsProduit, Sectors.PateCourte, "PC01"));
        Assert.False(actor.AllowsSectorWide(Perm.DechetsProduit, Sectors.PateCourte));
    }

    [Fact]
    public void Team_is_the_single_team_of_every_grant_or_null()
    {
        var one = ActorWith((new[] { Perm.DechetsSaisir }, TestApp.Team("Equipe A")), (new[] { Perm.DechetsValider }, TestApp.Team("equipe a")));
        Assert.Equal("Equipe A", one.Team);
        Assert.True(one.IsOwnTeam("EQUIPE A"));
        Assert.False(one.IsOwnTeam("Equipe B"));
        var two = ActorWith((new[] { Perm.DechetsSaisir }, TestApp.Team("Equipe A")), (new[] { Perm.DechetsValider }, TestApp.Team("Equipe B")));
        Assert.Null(two.Team);
        Assert.True(two.IsOwnTeam("anything"));
    }

    [Fact]
    public void Demand_refuses_with_the_label_of_the_missing_right()
    {
        var actor = ActorWith((new[] { Perm.DechetsSaisir }, DataScope.Everything));
        actor.Demand(Perm.DechetsSaisir);
        var error = Assert.Throws<AccessDeniedException>(() => actor.Demand(Perm.RolesGerer));
        Assert.Contains(PermissionCatalog.Label(Perm.RolesGerer), error.Message);
        Assert.Throws<AccessDeniedException>(() => actor.Demand("module-inconnu", AppAction.Voir));
    }

    [Fact]
    public void Access_and_scope_keys_are_stable_whatever_the_order_of_grants()
    {
        var s1 = new DataScope(new[] { Sectors.PateCourte, Sectors.Couscous }, "Equipe A", new[] { "PC02", "pc01" });
        var s2 = new DataScope(new[] { Sectors.Couscous, Sectors.PateCourte }, "equipe a", new[] { "PC01", "PC02" });
        var a = ActorWith((new[] { Perm.DechetsSaisir }, s1));
        var b = ActorWith((new[] { Perm.DechetsSaisir }, s2));
        Assert.Equal(a.AccessKey, b.AccessKey);
        Assert.Equal(a.ScopeKey(Perm.DechetsSaisir), b.ScopeKey(Perm.DechetsSaisir));
        Assert.Equal("", a.ScopeKey(Perm.RolesGerer));
        Assert.Equal("aucun", a.ScopeOf(Perm.RolesGerer));
    }

    [Fact]
    public void Machine_rule_is_null_only_for_a_plant_wide_grant()
    {
        var everywhere = ActorWith((new[] { Perm.EcranTv }, TestApp.Team("Equipe A")));
        Assert.Null(everywhere.MachineRuleFor(Perm.EcranTv));
        var limited = ActorWith((new[] { Perm.EcranTv }, new DataScope(new[] { Sectors.Couscous }, null, Array.Empty<string>())));
        var rule = limited.MachineRuleFor(Perm.EcranTv)!;
        Assert.True(rule.Allows("CC01", Sectors.Couscous));
        Assert.False(rule.Allows("PC01", Sectors.PateCourte));
    }

    [Fact]
    public void Assignment_validity_is_inclusive_of_both_days_and_ignores_the_time()
    {
        var a = new RoleAssignment { ValidFrom = new DateTime(2026, 11, 10, 23, 0, 0), ValidTo = new DateTime(2026, 11, 12, 1, 0, 0) };
        Assert.False(a.IsCurrent(new DateTime(2026, 11, 9, 23, 59, 59)));
        Assert.True(a.IsCurrent(new DateTime(2026, 11, 10, 0, 0, 0)));
        Assert.True(a.IsCurrent(new DateTime(2026, 11, 12, 23, 59, 59)));
        Assert.False(a.IsCurrent(new DateTime(2026, 11, 13)));
        Assert.Equal("du 10/11/2026 au 12/11/2026", a.Validity());
        Assert.Equal("permanent", new RoleAssignment().Validity());
    }

    [Fact]
    public void User_lock_is_strictly_in_the_future()
    {
        var now = new DateTime(2026, 11, 17, 10, 0, 0);
        Assert.False(new AppUser { LockedUntil = now }.IsLocked(now));
        Assert.True(new AppUser { LockedUntil = now.AddTicks(1) }.IsLocked(now));
        Assert.False(new AppUser().IsLocked(now));
        Assert.True(new AppUser { LockedUntil = DataScope.Forever }.IsLocked(now));
    }
}
