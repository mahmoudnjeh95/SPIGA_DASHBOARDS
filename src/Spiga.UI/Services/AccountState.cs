using Spiga.Core.Security;

namespace Spiga.UI.Services;

public enum AccountStateKind
{
    Active,
    PasswordToChange,
    Locked,
    // Switched on, but no role is worth anything today: the sign-in is refused.
    NoRights,
    Disabled,
}

// What an account can do today, as the sign-in would answer.
public sealed record AccountState(AccountStateKind Kind, string Label, string Chip)
{
    public static readonly IReadOnlyList<(AccountStateKind Kind, string Label)> Kinds = new[]
    {
        (AccountStateKind.Active, "Actifs"), (AccountStateKind.PasswordToChange, "Mot de passe à changer"), (AccountStateKind.Locked, "Bloqués"),
        (AccountStateKind.NoRights, "Sans droit aujourd'hui"), (AccountStateKind.Disabled, "Désactivés"),
    };

    public static AccountState Of(AppUser user, IEnumerable<Role> roles, DateTime now)
    {
        if (!user.IsActive)
            return new(AccountStateKind.Disabled, "Désactivé", "");
        if (user.IsLocked(now))
            return new(AccountStateKind.Locked, "Bloqué", "bad");
        var inactive = roles.Where(r => !r.IsActive).Select(r => r.Id).ToHashSet();
        if (!user.Assignments.Any(a => a.IsCurrent(now) && !inactive.Contains(a.RoleId)))
        {
            var given = user.Assignments.Where(a => !inactive.Contains(a.RoleId)).ToList();
            var next = given.Where(a => a.ValidFrom is { } from && from.Date > now.Date).Min(a => a.ValidFrom);
            var last = given.Where(a => a.ValidTo is { } to && to.Date < now.Date).Max(a => a.ValidTo);
            return new(AccountStateKind.NoRights,
                next is { } n ? $"À partir du {n:dd/MM/yyyy}" : last is { } l ? $"Droits expirés le {l:dd/MM/yyyy}" : given.Count > 0 ? "Droits expirés" : "Aucun rôle actif",
                next == null ? "bad" : "warn");
        }
        return user.MustChangePassword
            ? new(AccountStateKind.PasswordToChange, "Mot de passe à changer", "warn")
            : new(AccountStateKind.Active, "Actif", "ok");
    }
}
