using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Spiga.UI.Services;

namespace Spiga.Web;

// The tab's sessionStorage, encrypted and signed by ASP.NET Data Protection:
// a reload keeps the sign-in, closing the tab ends it. A TV remembered on
// this device ("Garder cet écran TV connecté") goes to localStorage instead,
// encrypted the same way: it survives the browser and the TV being closed.
public sealed class BrowserSessionStore(ProtectedSessionStorage storage, ProtectedLocalStorage device, DemoMode demo) : ISessionStore
{
    // The demonstration shares the browser's storage with the real site: names of its own.
    private readonly string Key = demo.StorageKey("spiga.session");
    private readonly string ModeKey = demo.StorageKey("spiga.mode");
    private readonly string DeviceKey = demo.StorageKey("spiga.tv-device");

    private sealed record Stored(int UserId, DateTime LastActivity);
    private sealed record StoredDevice(int UserId, string Stamp);

    public bool CanRememberDevice => true;

    public async Task RememberDeviceAsync(int userId, string stamp)
    {
        try { await device.SetAsync(DeviceKey, new StoredDevice(userId, stamp)); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or TaskCanceledException) { }
    }

    public async Task<(int UserId, string Stamp)?> LoadDeviceAsync()
    {
        try
        {
            var result = await device.GetAsync<StoredDevice>(DeviceKey);
            return result.Success && result.Value != null ? (result.Value.UserId, result.Value.Stamp) : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or System.Security.Cryptography.CryptographicException or TaskCanceledException)
        {
            return null;
        }
    }

    public async Task ForgetDeviceAsync()
    {
        try { await device.DeleteAsync(DeviceKey); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or TaskCanceledException) { }
    }

    public async Task SaveAsync(int userId, DateTime lastActivity)
    {
        try { await storage.SetAsync(Key, new Stored(userId, lastActivity)); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or TaskCanceledException) { }
    }

    public async Task<(int UserId, DateTime LastActivity)?> LoadAsync()
    {
        try
        {
            var result = await storage.GetAsync<Stored>(Key);
            return result.Success && result.Value != null ? (result.Value.UserId, result.Value.LastActivity) : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or System.Security.Cryptography.CryptographicException or TaskCanceledException)
        {
            return null;
        }
    }

    public async Task SaveModeAsync(SpigaMode? mode)
    {
        try
        {
            if (mode is { } m) await storage.SetAsync(ModeKey, m.ToString());
            else await storage.DeleteAsync(ModeKey);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or TaskCanceledException) { }
    }

    public async Task<SpigaMode?> LoadModeAsync()
    {
        try
        {
            var result = await storage.GetAsync<string>(ModeKey);
            return result.Success && Enum.TryParse<SpigaMode>(result.Value, out var m) ? m : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or System.Security.Cryptography.CryptographicException or TaskCanceledException)
        {
            return null;
        }
    }

    public async Task ClearAsync()
    {
        try { await storage.DeleteAsync(ModeKey); await storage.DeleteAsync(Key); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.JSInterop.JSException or TaskCanceledException) { }
    }
}
