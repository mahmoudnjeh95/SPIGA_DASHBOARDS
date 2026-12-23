using Spiga.Core.Security;
using Spiga.UI.Services;
using Xunit;

namespace Spiga.Tests;

// ADM-14: the list says what the sign-in would answer.
public class AccountStateTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0);
    private static readonly Role[] Roles = { new() { Id = 1, IsActive = true }, new() { Id = 2, IsActive = false } };

    private static string Of(params (int Role, int? From, int? To)[] given)
        => AccountState.Of(new AppUser
        {
            Assignments = given.Select(g => new RoleAssignment
            {
                RoleId = g.Role, ValidFrom = g.From is { } f ? Now.Date.AddDays(f) : null, ValidTo = g.To is { } t ? Now.Date.AddDays(t) : null,
            }).ToList(),
        }, Roles, Now).Label;

    [Fact]
    public void Rights_of_another_time_are_not_active()
    {
        Assert.Equal("Actif", Of((1, null, null)));
        Assert.Equal("Actif", Of((1, 0, 0)));
        Assert.Equal("Droits expirés le 22/12/2026", Of((1, null, -5), (1, null, -1)));
        Assert.Equal("À partir du 26/12/2026", Of((1, null, -1), (1, 3, null)));
        Assert.Equal("Aucun rôle actif", Of((2, null, null)));
        Assert.Equal("Aucun rôle actif", Of());
    }

    [Fact]
    public void Disabled_and_locked_come_first()
    {
        Assert.Equal(AccountStateKind.Disabled, AccountState.Of(new AppUser { IsActive = false, LockedUntil = Now.AddHours(1) }, Roles, Now).Kind);
        Assert.Equal(AccountStateKind.Locked, AccountState.Of(new AppUser { LockedUntil = Now.AddHours(1) }, Roles, Now).Kind);
    }
}
