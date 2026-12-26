using Spiga.Core.Audit;

namespace Spiga.Core.Security;

// Where the session runs: the PC name on the desktop, the client address
// on the web. Written in every audit line.
public sealed class ClientInfo
{
    public string Workstation { get; set; } = Environment.MachineName;
}

public enum LoginStatus
{
    Success,
    InvalidCredentials,
    Locked,
    Disabled,
    NoRole,
}

public sealed record LoginResult(LoginStatus Status, Actor? Actor = null, string Message = "")
{
    public bool MustChangePassword => Actor?.User.MustChangePassword == true;
}

public sealed class AuthService(
    IUserStore users, IRoleStore roles, ISettingsStore settings, IAuditLog audit, TimeProvider clock, ClientInfo client)
{
    private const string InvalidMessage = "Identifiant ou mot de passe incorrect.";
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(2);

    private DateTime Now => clock.GetLocalNow().DateTime;

    public async Task<SecurityPolicy> GetPolicyAsync()
        => await settings.GetAsync<SecurityPolicy>(SettingKeys.SecurityPolicy) ?? new SecurityPolicy();

    public async Task<bool> NeedsSetupAsync() => await users.CountAsync() == 0;

    // First start only: creates the first administrator, and the role
    // templates when asked. Refused as soon as any account exists, so the
    // setup page cannot be replayed.
    public async Task<Actor> CreateFirstAdminAsync(string login, string displayName, string password, bool installTemplates = false)
    {
        if (!await NeedsSetupAsync())
            throw new RuleViolationException("L'application est déjà installée : connectez-vous avec un compte existant.");
        login = AccessAdminService.CheckLogin(login);
        if (string.IsNullOrWhiteSpace(displayName))
            throw new RuleViolationException("Indiquez le nom de l'administrateur.");
        var error = (await GetPolicyAsync()).CheckPassword(password);
        if (error != null)
            throw new RuleViolationException(error);

        var adminRole = await roles.GetByCodeAsync(RoleTemplates.AdminCode)
            ?? throw new InvalidOperationException("Rôle Administrateur introuvable : la base n'a pas été initialisée.");
        var user = new AppUser
        {
            Login = login,
            DisplayName = displayName.Trim(),
            PasswordHash = PasswordHasher.Hash(password),
            MustChangePassword = false,
            IsActive = true,
            CreatedAt = Now,
            PasswordChangedAt = Now,
            LastLoginAt = Now,
            Assignments = { new RoleAssignment { RoleId = adminRole.Id, RoleName = adminRole.Name, Scope = DataScope.Everything } },
        };
        // The check above gives the message early; this one is the guard: the
        // insert happens only while no account exists, in one step.
        user.Id = await users.InsertFirstAsync(user)
            ?? throw new RuleViolationException("L'application est déjà installée : connectez-vous avec un compte existant.");
        var templates = installTemplates ? await AccessAdminService.InstallTemplatesAsync(roles) : 0;
        await Write(login, AuditActions.SetupDone, login,
            $"Compte {login} créé avec le rôle Administrateur{(templates > 0 ? $" ; {Plural.Of(templates, "rôle type créé", "rôles types créés")}" : "")}.");
        return await BuildActorAsync(user) ?? throw new InvalidOperationException("Administrateur sans rôle.");
    }

    // The user's current assignments of active roles. Null when none: the
    // account cannot do anything and is refused at sign-in.
    public async Task<Actor?> BuildActorAsync(AppUser user)
    {
        var allRoles = (await roles.ListAsync()).ToDictionary(r => r.Id);
        var grants = user.Assignments
            .Where(a => a.IsCurrent(Now))
            .Select(a => (Role: allRoles.GetValueOrDefault(a.RoleId), Assignment: a))
            .Where(g => g.Role is { IsActive: true })
            .Select(g => new Actor.Grant(g.Role!, g.Assignment))
            .ToList();
        return grants.Count == 0 ? null : new Actor(user, grants);
    }

    private async Task<bool> IsAdministratorAsync(AppUser user)
    {
        var allRoles = (await roles.ListAsync()).ToDictionary(r => r.Id);
        return user.Assignments.Any(a => a.IsCurrent(Now) && allRoles.TryGetValue(a.RoleId, out var r) && AccessAdminService.Administers(r));
    }

    public async Task<LoginResult> LoginAsync(string login, string password)
    {
        login = (login ?? "").Trim();
        var user = string.IsNullOrEmpty(login) ? null : await users.GetByLoginAsync(login);
        if (user == null)
        {
            PasswordHasher.Verify(password ?? "", PasswordHasher.Decoy);
            await Write(login, AuditActions.LoginFailed, login, "Identifiant inconnu.");
            return new LoginResult(LoginStatus.InvalidCredentials, Message: InvalidMessage);
        }

        if (user.IsLocked(Now))
        {
            await Write(user.Login, AuditActions.LoginRefused, user.Login, "Compte bloqué.");
            return new LoginResult(LoginStatus.Locked, Message: LockedMessage(user));
        }

        var policy = await GetPolicyAsync();
        if (!PasswordHasher.Verify(password ?? "", user.PasswordHash))
        {
            user.FailedAttempts = await users.AddFailedAttemptAsync(user.Id);
            var locked = user.FailedAttempts >= policy.MaxFailedAttempts;
            if (locked)
            {
                user.LockedUntil = policy.LockoutMinutes > 0 ? Now.AddMinutes(policy.LockoutMinutes)
                    : await IsAdministratorAsync(user) ? Now.AddMinutes(SecurityPolicy.AdminLockoutMinutes)
                    : DataScope.Forever;
                user.FailedAttempts = 0;
                await users.LockAsync(user.Id, user.LockedUntil.Value);
            }
            await Write(user.Login, locked ? AuditActions.AccountLocked : AuditActions.LoginFailed, user.Login,
                locked ? $"{policy.MaxFailedAttempts} échecs consécutifs." : "Mot de passe incorrect.");
            return locked
                ? new LoginResult(LoginStatus.Locked, Message: LockedMessage(user))
                : new LoginResult(LoginStatus.InvalidCredentials, Message: InvalidMessage);
        }

        if (!user.IsActive)
        {
            await Write(user.Login, AuditActions.LoginRefused, user.Login, "Compte désactivé.");
            return new LoginResult(LoginStatus.Disabled, Message: "Ce compte est désactivé. Contactez un administrateur.");
        }

        user.FailedAttempts = 0;
        user.LockedUntil = null;
        await users.ClearFailuresAsync(user.Id);
        var actor = await BuildActorAsync(user);
        if (actor == null)
        {
            await Write(user.Login, AuditActions.LoginRefused, user.Login, "Aucun rôle actif.");
            return new LoginResult(LoginStatus.NoRole, Message: "Aucun rôle actif n'est attribué à ce compte. Contactez un administrateur.");
        }
        user.LastLoginAt = Now;
        await users.SetLastLoginAsync(user.Id, Now);
        await Write(user.Login, AuditActions.LoginOk, user.Login, $"Rôles : {actor.RoleNames}.");
        return new LoginResult(LoginStatus.Success, actor);
    }

    public async Task ChangePasswordAsync(Actor actor, string currentPassword, string newPassword)
    {
        var user = await users.GetAsync(actor.User.Id) ?? throw new RuleViolationException("Compte introuvable.");
        if (!PasswordHasher.Verify(currentPassword ?? "", user.PasswordHash))
            throw new RuleViolationException("Le mot de passe actuel est incorrect.");
        var error = (await GetPolicyAsync()).CheckPassword(newPassword);
        if (error != null)
            throw new RuleViolationException(error);
        if (PasswordHasher.Verify(newPassword, user.PasswordHash))
            throw new RuleViolationException("Le nouveau mot de passe doit être différent de l'actuel.");

        var hash = PasswordHasher.Hash(newPassword);
        // Reset by an administrator meanwhile: the reset stays.
        if (!await users.SetPasswordAsync(user.Id, hash, mustChange: false, changedAt: Now, onlyIfHash: user.PasswordHash))
            throw new RuleViolationException("Le mot de passe actuel est incorrect.");
        actor.User.MustChangePassword = false;
        actor.User.PasswordHash = hash;
        await Write(actor.Login, AuditActions.PasswordChanged, actor.Login, "");
    }

    // Re-reads the account and its role, so a change made by an
    // administrator applies at the next navigation without signing out.
    public async Task<Actor?> RefreshAsync(Actor actor)
    {
        var user = await users.GetAsync(actor.User.Id);
        if (user == null || !user.IsActive || user.IsLocked(Now))
            return null;
        return await BuildActorAsync(user);
    }

    // Web host, page reloaded: the tab's stored session is taken back if the
    // account is still active and the inactivity limit has not passed.
    public async Task<Actor?> ResumeAsync(int userId, DateTime lastActivity)
    {
        var policy = await GetPolicyAsync();
        var limit = policy.SessionTimeoutMinutes > 0 ? TimeSpan.FromMinutes(policy.SessionTimeoutMinutes) : TimeSpan.FromHours(12);
        // The stored time was written by this server: one in the future (a
        // forged value, or the server's clock set back) would never expire, so
        // it ends the session too. A small margin covers clock adjustments.
        var age = Now - lastActivity;
        if (age >= limit || age < -MaxClockSkew)
            return null;
        var user = await users.GetAsync(userId);
        if (user == null || !user.IsActive || user.IsLocked(Now) || user.MustChangePassword)
            return null;
        return await BuildActorAsync(user);
    }

    // Écran TV remembered on a device ("Garder cet écran TV connecté"): what
    // the device keeps, tied to the account's password, so changing or
    // resetting the password (or disabling the account) ends it.
    public static string DeviceStamp(AppUser user)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"spiga-tv|{user.Id}|{user.PasswordHash}")))[..32];

    public async Task<string?> DeviceStampAsync(int userId)
        => await users.GetAsync(userId) is { } user ? DeviceStamp(user) : null;

    // The TV turned on again: its remembered account, if still valid.
    public async Task<Actor?> ResumeDeviceAsync(int userId, string stamp)
    {
        var user = await users.GetAsync(userId);
        if (user == null || !user.IsActive || user.IsLocked(Now) || user.MustChangePassword
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(DeviceStamp(user)), System.Text.Encoding.ASCII.GetBytes(stamp ?? "")))
            return null;
        var actor = await BuildActorAsync(user);
        if (actor == null)
            return null;
        user.LastLoginAt = Now;
        await users.SetLastLoginAsync(user.Id, Now);
        await Write(user.Login, AuditActions.LoginOk, user.Login, "Écran TV mémorisé sur cet appareil.");
        return actor;
    }

    public async Task SetThemeAsync(Actor actor, string theme)
    {
        theme = theme == "dark" ? "dark" : "light";
        await users.SetThemeAsync(actor.User.Id, theme);
        actor.User.Theme = theme;
    }

    public Task LogoutAsync(Actor actor) => Write(actor.Login, AuditActions.Logout, actor.Login, "");

    public Task SessionLockedAsync(Actor actor) => Write(actor.Login, AuditActions.SessionLocked, actor.Login, "Inactivité.");

    private string LockedMessage(AppUser user)
        => user.LockedUntil >= DataScope.Forever.AddDays(-1)
            ? "Ce compte est bloqué. Un administrateur doit le débloquer."
            : $"Ce compte est bloqué jusqu'à {user.LockedUntil:HH:mm}.";

    private Task Write(string login, string action, string target, string details)
        => audit.WriteAsync(new AuditEntry
        {
            At = Now,
            UserLogin = string.IsNullOrEmpty(login) ? "(vide)" : login,
            Module = Modules.Utilisateurs,
            Action = action,
            Target = target,
            Details = details,
            Workstation = client.Workstation,
        });
}
