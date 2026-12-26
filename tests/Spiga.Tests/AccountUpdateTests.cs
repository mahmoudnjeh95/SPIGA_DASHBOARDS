using Dapper;
using Spiga.Core.Security;

namespace Spiga.Tests;

// An account changed by two people at once: each change keeps to its own
// columns, so none undoes the other.
public class AccountUpdateTests
{
    [Fact]
    public async Task Each_change_leaves_the_other_columns_alone()
    {
        using var app = new TestApp();
        var id = (await app.SetupAdminAsync()).User.Id;
        var at = new DateTime(2026, 11, 18, 8, 0, 0);
        async Task Changes(Func<Task> change, params string[] expected)
        {
            var before = await RowAsync(app, id);
            await change();
            var after = await RowAsync(app, id);
            Assert.Equal(expected.Order(), after.Keys.Where(k => k != "UpdatedAt" && !Equals(before[k], after[k])).Order());
        }

        await Changes(() => app.Users.SetProfileAsync(id, "Autre nom", false), "DisplayName", "IsActive");
        await Changes(() => app.Users.SetThemeAsync(id, "dark"), "Theme");
        await Changes(() => app.Users.SetLastLoginAsync(id, at), "LastLoginAt");
        await Changes(() => app.Users.AddFailedAttemptAsync(id), "FailedAttempts");
        await Changes(() => app.Users.LockAsync(id, at), "FailedAttempts", "LockedUntil");
        await Changes(() => app.Users.ClearFailuresAsync(id), "LockedUntil");
        await Changes(() => app.Users.SetPasswordAsync(id, "h1", true), "PasswordHash", "MustChangePassword");
        await Changes(() => app.Users.SetPasswordAsync(id, "h2", false, at), "PasswordHash", "MustChangePassword", "PasswordChangedAt");
    }

    [Fact]
    public async Task A_password_reset_meanwhile_is_not_replaced()
    {
        using var app = new TestApp();
        var id = (await app.SetupAdminAsync()).User.Id;
        var read = (await app.Users.GetAsync(id))!.PasswordHash;
        Assert.True(await app.Users.SetPasswordAsync(id, "reset", true));
        Assert.False(await app.Users.SetPasswordAsync(id, "mine", false, app.Clock.Now, onlyIfHash: read));
        var user = (await app.Users.GetAsync(id))!;
        Assert.Equal(("reset", true), (user.PasswordHash, user.MustChangePassword));
    }

    // Read then written back, attempts sent together counted as one.
    [Fact]
    public async Task Wrong_passwords_sent_together_are_all_counted()
    {
        using var app = new TestApp();
        var id = (await app.SetupAdminAsync()).User.Id;
        var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => app.Users.AddFailedAttemptAsync(id))));
        Assert.Equal(Enumerable.Range(1, 8), counts.Order());
    }

    private static async Task<Dictionary<string, object?>> RowAsync(TestApp app, int id)
    {
        using var c = await app.Db.OpenAsync();
        var row = (IDictionary<string, object?>)await c.QuerySingleAsync("SELECT * FROM Users WHERE Id = @id", new { id });
        return new Dictionary<string, object?>(row);
    }
}
