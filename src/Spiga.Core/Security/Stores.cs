namespace Spiga.Core.Security;

// Persistence contracts, implemented by Spiga.Data.

public interface IRoleStore
{
    // With permissions, assignable roles and holder counts.
    Task<IReadOnlyList<Role>> ListAsync();
    Task<Role?> GetAsync(int id);
    Task<Role?> GetByCodeAsync(string code);
    Task<int> InsertAsync(Role role);
    Task UpdateAsync(Role role);
    Task DeleteAsync(int id);
}

public interface IUserStore
{
    Task<int> CountAsync();

    // With their role assignments.
    Task<IReadOnlyList<AppUser>> ListAsync();
    Task<AppUser?> GetAsync(int id);
    Task<AppUser?> GetByLoginAsync(string login);
    Task<int> InsertAsync(AppUser user);

    // First run: inserts the account only while there is no account at all,
    // as one atomic step (two setup pages submitted together cannot both
    // create an administrator). Null when an account already exists.
    Task<int?> InsertFirstAsync(AppUser user);

    // Each change writes its own columns only: an account read a moment ago
    // and saved whole would undo what somebody else changed meanwhile (a
    // theme saved over a deactivation).
    Task SetProfileAsync(int userId, string displayName, bool isActive);
    Task SetThemeAsync(int userId, string theme);
    Task SetLastLoginAsync(int userId, DateTime at);

    // onlyIfHash: saved only while the account still has that password.
    // changedAt null: the date is left as it is. False when nothing was saved.
    Task<bool> SetPasswordAsync(int userId, string passwordHash, bool mustChange, DateTime? changedAt = null, string? onlyIfHash = null);

    // One more wrong password, counted by the database: the attempts so far.
    Task<int> AddFailedAttemptAsync(int userId);

    // Locks the account and starts the count again.
    Task LockAsync(int userId, DateTime until);

    // No wrong password counted, not locked.
    Task ClearFailuresAsync(int userId);

    Task SetAssignmentsAsync(int userId, IReadOnlyList<RoleAssignment> assignments);
}

public interface ISettingsStore
{
    Task<T?> GetAsync<T>(string key) where T : class;
    Task SetAsync<T>(string key, T value, string updatedBy) where T : class;
}

public static class SettingKeys
{
    public const string SecurityPolicy = "security.policy";
    public const string OvertimeRule = "pointage.heures-sup";
    public const string AttentionRules = "vue-ensemble.a-traiter";
    public const string PermutationRule = "pointage.permutation";
    public const string PromotionRule = "polyvalence.note-presence";
    public const string AbsenceRateRule = "absences.taux";
    public const string WasteRule = "dechets.saisie";

    // The PDF of the web dashboard and Écran TV document slide (base64 in the value).
    public const string ScreenDocument = "tableau-de-bord.document";

    // One account's own dashboard slides; those of a hall screen without
    // account (PC name, "kiosk" or "tv"). AppSettings.Key holds 100 characters.
    public static string UserSlides(int userId) => $"tableau-de-bord.diapositives.{userId}";

    // The machines one account chose to see on Mon poste.
    public static string UserPosteMachines(int userId) => $"mon-poste.machines.{userId}";

    public static string ScreenSlides(string workstation, string screen)
        => $"tableau-de-bord.diapositives.{screen}.{(workstation.Length > 50 ? workstation[..50] : workstation).ToUpperInvariant()}";
}
