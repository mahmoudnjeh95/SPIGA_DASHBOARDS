using Spiga.Core.Security;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// The name behind a login, for the lists that keep who did what: « Salah
// Trabelsi », not « oper.c ». The login while the name is not known (account
// deleted, application database down).
public sealed class PeopleNames(IUserStore users, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>();
    private DateTimeOffset? _readAt;

    public async Task LoadAsync()
    {
        if (_readAt is { } at && clock.GetUtcNow() - at < Lifetime)
            return;
        try
        {
            _names = (await users.ListAsync()).Where(u => !string.IsNullOrWhiteSpace(u.DisplayName))
                .GroupBy(u => u.Login, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().DisplayName.Trim(), StringComparer.OrdinalIgnoreCase);
            _readAt = clock.GetUtcNow();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Log("Noms des comptes illisibles, identifiants affichés : " + ex.Message);
        }
    }

    public string Of(string? login) => string.IsNullOrEmpty(login) ? "" : _names.GetValueOrDefault(login, login);
}
