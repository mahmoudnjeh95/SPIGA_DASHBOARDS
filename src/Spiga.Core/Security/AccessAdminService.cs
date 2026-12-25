using System.Text.RegularExpressions;
using Spiga.Core.Audit;

namespace Spiga.Core.Security;

// A field of the account form and what is wrong with it (CheckUserAsync).
public sealed record FieldProblem(string Field, string Message);

public sealed record UserDraft(string Login, string DisplayName, IReadOnlyList<RoleAssignment> Assignments, bool IsActive = true);

public sealed record RoleChange(string Name, string Description, bool IsActive, PermissionSet Permissions, IReadOnlyList<int> AssignableRoleIds);

public sealed record PlatformChange(string Name, string Description, bool IsActive, IReadOnlyList<PlatformMachine> Machines);

// Users, roles and security rules. Every method checks the caller's rights
// itself and writes the audit trail.
//
// Two levels of administration:
//  - "Gérer les rôles": defines roles and gives any role (Administrateur only
//    by an administrator);
//  - "Créer et modifier des comptes" alone (delegated): gives only the roles
//    its own roles list as assignable, only inside its own scope, and only
//    to accounts that hold nothing else.
// No change may leave the application without an active administrator.
//
// Roles are given over a scope: a team and platforms (named groups of
// machines, "Gérer les plateformes").
public sealed partial class AccessAdminService(
    IUserStore users, IRoleStore roles, IPlatformStore platforms, ISettingsStore settings, IAuditLog audit, TimeProvider clock, ClientInfo client)
{
    private DateTime Now => clock.GetLocalNow().DateTime;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,39}$")]
    private static partial Regex LoginPattern();

    public static string CheckLogin(string login)
    {
        login = (login ?? "").Trim().ToLowerInvariant();
        if (!LoginPattern().IsMatch(login))
            throw new RuleViolationException("L'identifiant doit faire 3 à 40 caractères : lettres minuscules, chiffres, point, tiret ou souligné.");
        return login;
    }

    // ---------- roles ----------

    public async Task<IReadOnlyList<Role>> ListRolesAsync(Actor actor)
    {
        actor.Demand(Perm.View(Modules.Utilisateurs));
        return await roles.ListAsync();
    }

    public async Task<Role> CreateRoleAsync(Actor actor, string name, string description, int? copyFromRoleId)
    {
        actor.Demand(Perm.RolesGerer);
        var existing = await roles.ListAsync();
        name = CheckRoleName(name, existing, null);
        var source = copyFromRoleId is { } id ? existing.FirstOrDefault(r => r.Id == id) : null;
        var role = new Role
        {
            Code = UniqueCode(name, existing),
            Name = name,
            Description = (description ?? "").Trim(),
            IsActive = true,
            Permissions = source?.EffectivePermissions.Clone() ?? new PermissionSet(),
            AssignableRoleIds = source?.AssignableRoleIds.ToList() ?? new List<int>(),
        };
        role.Id = await roles.InsertAsync(role);
        await Write(actor, AuditActions.RoleCreated, role.Name, source == null ? "Rôle vide." : $"Copie de {source.Name}.",
            null, role.Permissions.Describe());
        return role;
    }

    public async Task UpdateRoleAsync(Actor actor, int roleId, RoleChange change)
    {
        actor.Demand(Perm.RolesGerer);
        var all = await roles.ListAsync();
        var role = all.FirstOrDefault(r => r.Id == roleId) ?? throw new RuleViolationException("Rôle introuvable.");
        if (role.IsSystem)
            throw new RuleViolationException("Le rôle Administrateur est un rôle système : il ne peut pas être modifié.");
        var name = CheckRoleName(change.Name, all, roleId);
        var assignable = change.AssignableRoleIds.Distinct().ToList();
        if (assignable.Any(id => all.FirstOrDefault(r => r.Id == id) is not { IsSystem: false }))
            throw new RuleViolationException("Le rôle Administrateur ne peut pas être délégué ; choisissez des rôles existants.");

        var updated = new Role
        {
            Id = role.Id, Code = role.Code, Name = name, Description = (change.Description ?? "").Trim(),
            IsActive = change.IsActive, Permissions = change.Permissions.Clone(), AssignableRoleIds = assignable,
        };
        await EnsureAnAdministratorRemains(rolesOverride: r => r.Id == roleId ? updated : r);
        await roles.UpdateAsync(updated);

        var diff = PermissionSet.Diff(role.Permissions, updated.Permissions);
        if (diff.Length > 0)
            await Write(actor, AuditActions.RoleUpdated, updated.Name, "", null, diff);
        var before = Properties(role, all);
        var after = Properties(updated, all);
        if (before != after)
            await Write(actor, AuditActions.RoleRenamed, updated.Name, "", before, after);
    }

    public async Task DeleteRoleAsync(Actor actor, int roleId)
    {
        actor.Demand(Perm.RolesGerer);
        var role = await roles.GetAsync(roleId) ?? throw new RuleViolationException("Rôle introuvable.");
        if (role.IsSystem)
            throw new RuleViolationException("Le rôle Administrateur ne peut pas être supprimé.");
        if (role.UserCount > 0)
            throw new RuleViolationException($"{Plural.Of(role.UserCount, "compte")} {(role.UserCount > 1 ? "ont" : "a")} le rôle « {role.Name} » : retirez-le-leur ou désactivez le rôle.");
        await roles.DeleteAsync(roleId);
        await Write(actor, AuditActions.RoleDeleted, role.Name, "", role.Permissions.Describe(), null);
    }

    public async Task<int> AddTemplatesAsync(Actor actor)
    {
        actor.Demand(Perm.RolesGerer);
        var count = await InstallTemplatesAsync(roles);
        if (count > 0)
            await Write(actor, AuditActions.RoleCreated, "Modèles", $"{Plural.Of(count, "rôle type ajouté", "rôles types ajoutés")}.", null, null);
        return count;
    }

    // Creates the templates whose name is not taken yet; returns how many.
    public static async Task<int> InstallTemplatesAsync(IRoleStore roles)
    {
        var existing = await roles.ListAsync();
        var created = new List<(Role Role, RoleTemplates.Template Template)>();
        foreach (var t in RoleTemplates.All)
        {
            if (existing.Any(r => r.Code == t.Code || string.Equals(r.Name, t.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            var role = new Role { Code = t.Code, Name = t.Name, Description = t.Description, Permissions = new PermissionSet(t.Permissions) };
            role.Id = await roles.InsertAsync(role);
            created.Add((role, t));
        }
        var all = await roles.ListAsync();
        foreach (var (role, t) in created.Where(c => c.Template.Assignable.Length > 0))
        {
            role.AssignableRoleIds = all.Where(r => t.Assignable.Contains(r.Code)).Select(r => r.Id).ToList();
            await roles.UpdateAsync(role);
        }
        return created.Count;
    }

    // ---------- platforms ----------

    public async Task<IReadOnlyList<Platform>> ListPlatformsAsync(Actor actor)
    {
        actor.Demand(Perm.View(Modules.Utilisateurs));
        return await platforms.ListAsync();
    }

    public async Task<Platform> CreatePlatformAsync(Actor actor, PlatformChange change)
    {
        actor.Demand(Perm.PlateformesGerer);
        var all = await platforms.ListAsync();
        var platform = CheckPlatform(change, all, null);
        platform.Id = await platforms.InsertAsync(platform);
        await Write(actor, AuditActions.PlatformCreated, platform.Name, "", null, platform.Describe());
        return platform;
    }

    // Takes effect for every account given this platform, at its next action.
    public async Task UpdatePlatformAsync(Actor actor, int platformId, PlatformChange change)
    {
        actor.Demand(Perm.PlateformesGerer);
        var all = await platforms.ListAsync();
        var before = all.FirstOrDefault(p => p.Id == platformId) ?? throw new RuleViolationException("Plateforme introuvable.");
        var updated = CheckPlatform(change, all, platformId);
        updated.Id = platformId;
        await platforms.UpdateAsync(updated);
        if (before.Describe() != updated.Describe())
            await Write(actor, AuditActions.PlatformUpdated, updated.Name,
                before.AssignmentCount > 0 ? (before.AssignmentCount == 1 ? "S'applique à l'attribution de rôle qui la nomme." : $"S'applique aux {before.AssignmentCount} attributions de rôle qui la nomment.") : "",
                before.Describe(), updated.Describe());
    }

    public async Task DeletePlatformAsync(Actor actor, int platformId)
    {
        actor.Demand(Perm.PlateformesGerer);
        var platform = (await platforms.ListAsync()).FirstOrDefault(p => p.Id == platformId)
                       ?? throw new RuleViolationException("Plateforme introuvable.");
        if (platform.AssignmentCount > 0)
            throw new RuleViolationException(
                $"{Plural.Of(platform.AssignmentCount, "attribution")} de rôle {(platform.AssignmentCount > 1 ? "utilisent" : "utilise")} « {platform.Name} » : retirez-la des comptes ou désactivez-la.");
        await platforms.DeleteAsync(platformId);
        await Write(actor, AuditActions.PlatformDeleted, platform.Name, "", platform.Describe(), null);
    }

    private static Platform CheckPlatform(PlatformChange change, IReadOnlyList<Platform> existing, int? exceptId)
    {
        var name = (change.Name ?? "").Trim();
        if (name.Length is < 3 or > 60)
            throw new RuleViolationException("Le nom de la plateforme doit faire 3 à 60 caractères.");
        if (existing.Any(p => p.Id != exceptId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new RuleViolationException($"Une plateforme « {name} » existe déjà.");
        var machines = (change.Machines ?? Array.Empty<PlatformMachine>())
            .Where(m => !string.IsNullOrWhiteSpace(m.MachineId))
            .Select(m => new PlatformMachine(m.MachineId.Trim(), (m.Sector ?? "").Trim()))
            .DistinctBy(m => m.MachineId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (machines.Count == 0)
            throw new RuleViolationException("Choisissez au moins une machine : une plateforme vide ne donne accès à rien.");
        if (machines.FirstOrDefault(m => !Plant.Sectors.All.Contains(m.Sector)) is { } unknown)
            throw new RuleViolationException($"La machine {unknown.MachineId} n'a pas de secteur connu.");
        return new Platform { Name = name, Description = (change.Description ?? "").Trim(), IsActive = change.IsActive, Machines = machines };
    }

    // ---------- users ----------

    // Every account for a manager of roles or a right over the whole plant;
    // a delegated manager sees its own account and those having a role inside
    // its scope (where it holds « Consulter comptes et rôles »), not the
    // others' accounts, roles and scopes.
    public async Task<IReadOnlyList<AppUser>> ListUsersAsync(Actor actor)
    {
        var view = Perm.View(Modules.Utilisateurs);
        actor.Demand(view);
        var all = await users.ListAsync();
        if (actor.Can(Perm.RolesGerer) || actor.CanUnrestricted(view))
            return all;
        var mine = actor.Grants.Where(g => g.Role.EffectivePermissions.Has(view)).Select(g => g.Scope).ToList();
        return all.Where(u => u.Id == actor.User.Id || u.Assignments.Any(a => mine.Any(a.Scope.IsWithin))).ToList();
    }

    // The roles this actor may give.
    public async Task<IReadOnlyList<Role>> AssignableRolesAsync(Actor actor)
    {
        var all = await roles.ListAsync();
        if (actor.Can(Perm.RolesGerer))
            return all.Where(r => !r.IsSystem || actor.IsAdministrator).ToList();
        if (!actor.Can(Perm.ComptesGerer))
            return Array.Empty<Role>();
        var ids = actor.Grants.Where(g => g.Role.EffectivePermissions.Has(Perm.ComptesGerer))
            .SelectMany(g => g.Role.AssignableRoleIds).ToHashSet();
        return all.Where(r => ids.Contains(r.Id) && !r.IsSystem).ToList();
    }

    // Whether this actor may change this account (roles, state, password).
    public async Task<bool> CanManageAsync(Actor actor, AppUser user)
    {
        if (actor.Can(Perm.RolesGerer))
            return actor.IsAdministrator || !await HoldsSystemRole(user);
        if (!actor.Can(Perm.ComptesGerer))
            return false;
        var assignable = (await AssignableRolesAsync(actor)).Select(r => r.Id).ToHashSet();
        return user.Assignments.All(a => assignable.Contains(a.RoleId) && WithinDelegation(actor, a.Scope));
    }

    // Everything wrong in a form at once, field by field ("login", "name",
    // "roles", "a0.role", "a0.team", "a0.dates"), with the checks of the save
    // itself: CreateUserAsync and UpdateUserAsync make them again.
    public async Task<IReadOnlyList<FieldProblem>> CheckUserAsync(Actor actor, UserDraft draft, bool isNew)
    {
        DemandAccountRights(actor);
        var problems = new List<FieldProblem>();
        if (isNew)
        {
            try
            {
                await CheckNewLogin(draft.Login);
            }
            catch (RuleViolationException ex)
            {
                problems.Add(new FieldProblem("login", ex.Message));
            }
        }
        if (string.IsNullOrWhiteSpace(draft.DisplayName))
            problems.Add(new FieldProblem("name", NameMissing));
        await CheckAssignments(actor, draft.Assignments, problems);
        return problems;
    }

    private const string NameMissing = "Indiquez le nom de l'utilisateur.";

    private async Task<string> CheckNewLogin(string typed)
    {
        var login = CheckLogin(typed);
        if (await users.GetByLoginAsync(login) != null)
            throw new RuleViolationException($"L'identifiant « {login} » est déjà utilisé.");
        return login;
    }

    // Returns the temporary password to hand to the user; it must be
    // changed at the first sign-in.
    public async Task<string> CreateUserAsync(Actor actor, UserDraft draft)
    {
        DemandAccountRights(actor);
        var login = await CheckNewLogin(draft.Login);
        if (string.IsNullOrWhiteSpace(draft.DisplayName))
            throw new RuleViolationException(NameMissing);
        var assignments = await CheckAssignments(actor, draft.Assignments);

        var temporary = PasswordHasher.GenerateTemporary();
        var user = new AppUser
        {
            Login = login,
            DisplayName = draft.DisplayName.Trim(),
            PasswordHash = PasswordHasher.Hash(temporary),
            MustChangePassword = true,
            IsActive = draft.IsActive,
            CreatedAt = Now,
            Assignments = assignments,
        };
        user.Id = await users.InsertAsync(user);
        await Write(actor, AuditActions.UserCreated, login, "", null, Describe(user));
        return temporary;
    }

    public async Task UpdateUserAsync(Actor actor, int userId, UserDraft draft)
    {
        DemandAccountRights(actor);
        var user = await users.GetAsync(userId) ?? throw new RuleViolationException("Utilisateur introuvable.");
        if (!await CanManageAsync(actor, user))
            throw new AccessDeniedException("Ce compte a des rôles que vous ne pouvez pas attribuer : seul un gestionnaire des rôles peut le modifier.");
        if (string.IsNullOrWhiteSpace(draft.DisplayName))
            throw new RuleViolationException(NameMissing);
        var assignments = await CheckAssignments(actor, draft.Assignments);
        if (user.Id == actor.User.Id && (!draft.IsActive || !SameAssignments(user.Assignments, assignments)))
            throw new RuleViolationException("Vous ne pouvez pas désactiver votre propre compte ni changer vos propres rôles.");

        var before = Describe(user);
        user.DisplayName = draft.DisplayName.Trim();
        user.IsActive = draft.IsActive;
        user.Assignments = assignments;
        await EnsureAnAdministratorRemains(usersOverride: u => u.Id == user.Id ? user : u);

        await users.UpdateAsync(user);
        await users.SetAssignmentsAsync(user.Id, assignments);
        var after = Describe(user);
        if (after != before)
            await Write(actor, AuditActions.UserUpdated, user.Login, "", before, after);
    }

    public async Task<string> ResetPasswordAsync(Actor actor, int userId)
    {
        var user = await ManageableForUnlock(actor, userId);
        var temporary = PasswordHasher.GenerateTemporary();
        user.PasswordHash = PasswordHasher.Hash(temporary);
        user.MustChangePassword = true;
        user.FailedAttempts = 0;
        user.LockedUntil = null;
        await users.UpdateAsync(user);
        await Write(actor, AuditActions.PasswordReset, user.Login, "Mot de passe temporaire, à changer à la connexion.", null, null);
        return temporary;
    }

    public async Task UnlockAsync(Actor actor, int userId)
    {
        var user = await ManageableForUnlock(actor, userId);
        user.FailedAttempts = 0;
        user.LockedUntil = null;
        await users.UpdateAsync(user);
        await Write(actor, AuditActions.AccountUnlocked, user.Login, "", null, null);
    }

    // ---------- security rules ----------

    public async Task<SecurityPolicy> GetPolicyAsync(Actor actor)
    {
        actor.Demand(Perm.View(Modules.Utilisateurs));
        return await settings.GetAsync<SecurityPolicy>(SettingKeys.SecurityPolicy) ?? new SecurityPolicy();
    }

    public async Task SavePolicyAsync(Actor actor, SecurityPolicy policy)
    {
        actor.Demand(Perm.SecuriteGerer);
        var error = policy.CheckSelf();
        if (error != null)
            throw new RuleViolationException(error);
        var before = await settings.GetAsync<SecurityPolicy>(SettingKeys.SecurityPolicy) ?? new SecurityPolicy();
        await settings.SetAsync(SettingKeys.SecurityPolicy, policy, actor.Login);
        await Write(actor, AuditActions.PolicyUpdated, "Sécurité", "", before.Describe(), policy.Describe());
    }

    // ---------- checks ----------

    private static void DemandAccountRights(Actor actor)
    {
        if (!actor.Can(Perm.ComptesGerer) && !actor.Can(Perm.RolesGerer))
            actor.Demand(Perm.ComptesGerer);
    }

    private async Task<AppUser> ManageableForUnlock(Actor actor, int userId)
    {
        actor.Demand(Perm.ComptesDebloquer);
        var user = await users.GetAsync(userId) ?? throw new RuleViolationException("Utilisateur introuvable.");
        if (!actor.Can(Perm.RolesGerer) && !await CanManageAsync(actor, user))
            throw new AccessDeniedException("Ce compte est hors des rôles et du périmètre que vous gérez.");
        if (!actor.IsAdministrator && await HoldsSystemRole(user))
            throw new AccessDeniedException("Seul un administrateur peut débloquer ou réinitialiser un administrateur.");
        return user;
    }

    // Without a list of problems, the first one is thrown; with it, all are
    // collected (CheckUserAsync) and the result is not to be saved.
    private async Task<List<RoleAssignment>> CheckAssignments(Actor actor, IReadOnlyList<RoleAssignment> requested, List<FieldProblem>? problems = null)
    {
        void Refuse(string field, Exception refusal)
        {
            if (problems == null)
                throw refusal;
            problems.Add(new FieldProblem(field, refusal.Message));
        }

        var result = new List<RoleAssignment>();
        if (requested.Count == 0)
        {
            Refuse("roles", new RuleViolationException("Attribuez au moins un rôle : un compte sans rôle ne peut rien faire."));
            return result;
        }
        var all = (await roles.ListAsync()).ToDictionary(r => r.Id);
        var assignable = (await AssignableRolesAsync(actor)).Select(r => r.Id).ToHashSet();
        var known = (await platforms.ListAsync()).ToDictionary(p => p.Id);
        for (var i = 0; i < requested.Count; i++)
        {
            // The platforms as stored, not as the screen sent them.
            var a = requested[i].Clone();
            if (a.Scope.Platforms.Any(p => !known.ContainsKey(p.Id)))
                Refuse($"a{i}.platforms", new RuleViolationException("Une plateforme attribuée n'existe plus."));
            a.Scope = a.Scope with
            {
                Platforms = a.Scope.Platforms.Select(p => p.Id).Distinct().Where(known.ContainsKey).Select(id => known[id]).ToList(),
            };
            if (!all.TryGetValue(a.RoleId, out var role))
            {
                Refuse($"a{i}.role", new RuleViolationException("Un rôle attribué n'existe plus."));
                continue;
            }
            if (role.IsSystem && !actor.IsAdministrator)
                Refuse($"a{i}.role", new AccessDeniedException("Seul un administrateur peut attribuer le rôle Administrateur."));
            else if (!assignable.Contains(role.Id))
                Refuse($"a{i}.role", new AccessDeniedException($"Vous ne pouvez pas attribuer le rôle « {role.Name} »."));
            else if (!actor.Can(Perm.RolesGerer) && !WithinDelegation(actor, a.Scope))
                Refuse($"a{i}.role", new AccessDeniedException($"Le périmètre « {a.Scope.Describe()} » dépasse le vôtre ({actor.ScopeOf(Perm.ComptesGerer)})."));
            if (a.ValidFrom is { } f && a.ValidTo is { } t && t.Date < f.Date)
                Refuse($"a{i}.dates", new RuleViolationException($"Rôle « {role.Name} » : la date de fin précède la date de début."));
            var copy = a.Clone();
            copy.RoleName = role.Name;
            copy.ValidFrom = a.ValidFrom?.Date;
            copy.ValidTo = a.ValidTo?.Date;
            result.Add(copy);
        }
        // Only the responsables (right "Couvrir plusieurs équipes") cover
        // several teams; anyone else is bound to one, the same on every role.
        if (result.Count == requested.Count && !result.Any(a => all[a.RoleId].EffectivePermissions.Has(Perm.EquipesMultiples)))
        {
            var teams = result.Select(a => a.Scope.Team ?? "").ToList();
            // The field to correct: one with no team, or not the team of the first role.
            var wrong = teams.FindIndex(t => t.Length == 0 || !string.Equals(t, teams[0], StringComparison.OrdinalIgnoreCase));
            if (wrong >= 0)
                Refuse($"a{wrong}.team", new RuleViolationException(
                    $"Seuls les responsables (droit « {PermissionCatalog.Label(Perm.EquipesMultiples)} ») couvrent plusieurs équipes : "
                    + "choisissez l'équipe de ce compte, la même sur chacun de ses rôles."));
        }
        return result;
    }

    private static bool WithinDelegation(Actor actor, DataScope scope)
        => actor.Grants.Where(g => g.Role.EffectivePermissions.Has(Perm.ComptesGerer)).Any(g => scope.IsWithin(g.Scope));

    private async Task<bool> HoldsSystemRole(AppUser user)
    {
        var system = (await roles.ListAsync()).Where(r => r.IsSystem).Select(r => r.Id).ToHashSet();
        return user.Assignments.Any(a => system.Contains(a.RoleId));
    }

    // At least one active account keeps, today, an active role that can
    // manage both roles and accounts.
    // A role that can administer the accounts: the system role, or one with
    // both the roles and the accounts rights.
    internal static bool Administers(Role r)
        => r.IsActive && (r.IsSystem || (r.Permissions.Has(Perm.RolesGerer) && r.Permissions.Has(Perm.ComptesGerer)));

    private async Task EnsureAnAdministratorRemains(Func<AppUser, AppUser>? usersOverride = null, Func<Role, Role>? rolesOverride = null)
    {
        var allRoles = (await roles.ListAsync()).Select(r => rolesOverride?.Invoke(r) ?? r).ToDictionary(r => r.Id);
        // A permanent administrator: an administering role held from today on
        // with no end date. One given for a limited time does not count, or the
        // site would be left with nobody able to administer it once the dates end.
        var admins = (await users.ListAsync())
            .Select(u => usersOverride?.Invoke(u) ?? u)
            .Count(u => u.IsActive && u.Assignments.Any(a => a.IsCurrent(Now) && a.ValidTo == null
                && allRoles.TryGetValue(a.RoleId, out var r) && Administers(r)));
        if (admins == 0)
            throw new RuleViolationException("Cette modification laisserait l'application sans administrateur permanent actif (un rôle d'administration sans date de fin).");
    }

    private static bool SameAssignments(IReadOnlyList<RoleAssignment> a, IReadOnlyList<RoleAssignment> b)
        => a.Select(x => x.Describe()).OrderBy(x => x).SequenceEqual(b.Select(x => x.Describe()).OrderBy(x => x));

    private static string CheckRoleName(string name, IReadOnlyList<Role> existing, int? exceptId)
    {
        name = (name ?? "").Trim();
        if (name.Length is < 3 or > 60)
            throw new RuleViolationException("Le nom du rôle doit faire 3 à 60 caractères.");
        if (existing.Any(r => r.Id != exceptId && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new RuleViolationException($"Un rôle « {name} » existe déjà.");
        return name;
    }

    private static string Properties(Role r, IReadOnlyList<Role> all)
        => $"{r.Name} — {r.Description} — {(r.IsActive ? "actif" : "inactif")} — attribuable : " +
           (r.AssignableRoleIds.Count == 0 ? "aucun" : string.Join(", ", all.Where(x => r.AssignableRoleIds.Contains(x.Id)).Select(x => x.Name)));

    private static string Describe(AppUser user)
        => $"{user.DisplayName} · {(user.IsActive ? "actif" : "désactivé")}\n" + string.Join("\n", user.Assignments.Select(a => a.Describe()));

    private static string UniqueCode(string name, IReadOnlyList<Role> existing)
    {
        var normalized = new string(name.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        var code = normalized.Length == 0 ? "role" : normalized;
        var candidate = code;
        for (var i = 2; existing.Any(r => r.Code == candidate); i++)
            candidate = $"{code}-{i}";
        return candidate;
    }

    private Task Write(Actor actor, string action, string target, string details, string? oldValue, string? newValue)
        => audit.WriteAsync(new AuditEntry
        {
            At = Now,
            UserLogin = actor.Login,
            Module = Modules.Utilisateurs,
            Action = action,
            Target = target,
            Details = details,
            OldValue = oldValue,
            NewValue = newValue,
            Workstation = client.Workstation,
        });
}
