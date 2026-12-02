using Spiga.Core.Security;

namespace Spiga.UI.Services;

// The signed-in user of one window (desktop) or one browser tab (web).
// Locks itself after the inactivity time of the security policy; the
// shell reports activity through Touch().
public sealed class UserSession : IDisposable
{
    private readonly AuthService _auth;
    private readonly TimeProvider _clock;
    private readonly ISessionStore _store;
    private readonly Timer _idleTimer;
    private DateTime _lastActivity;

    public UserSession(AuthService auth, TimeProvider clock, ISessionStore store)
    {
        _auth = auth;
        _clock = clock;
        _store = store;
        _idleTimer = new Timer(_ => CheckIdle(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
    }

    public Actor? Actor { get; private set; }
    public bool IsLocked { get; private set; }

    // A hall screen (kiosk PC, TV window): the dashboard shown without
    // sign-in, under ScreenAccount (read only, whole plant). Never locked,
    // never written to the tab's store or the sign-in journal.
    public bool IsScreen { get; private set; }

    public void EnterScreen(Actor screen)
    {
        Actor = screen;
        IsScreen = true;
        IsLocked = false;
        Notify();
    }

    // "Se connecter" on a kiosk: the sign-in form instead of the screen.
    public void LeaveScreen()
    {
        if (!IsScreen)
            return;
        Actor = null;
        IsScreen = false;
        Notify();
    }
    public SecurityPolicy Policy { get; private set; } = new();

    // This device is a TV remembered for the account ("Garder cet écran TV
    // connecté"): only SPIGA TV opens, and signing out forgets the device.
    public bool OnTvDevice { get; private set; }
    public bool CanRememberDevice => _store.CanRememberDevice;

    // Right after sign-in, the box ticked: the device opens SPIGA TV directly
    // from now on, without the password.
    public async Task RememberDeviceAsync()
    {
        if (Actor == null || IsScreen || await _auth.DeviceStampAsync(Actor.User.Id) is not { } stamp)
            return;
        await _store.RememberDeviceAsync(Actor.User.Id, stamp);
        OnTvDevice = true;
        Notify();
    }

    // The TV (or its browser) started again: the account remembered on it.
    public async Task<bool> TryResumeDeviceAsync()
    {
        if (await _store.LoadDeviceAsync() is not { } d)
            return false;
        var actor = await _auth.ResumeDeviceAsync(d.UserId, d.Stamp);
        if (actor == null || !actor.CanEverywhere(Perm.EcranTv))
        {
            await _store.ForgetDeviceAsync();
            return false;
        }
        OnTvDevice = true;
        await SignInAsync(actor);
        return true;
    }

    // Shown before sign-in (login page); the user's own choice afterwards.
    public string Theme => Actor?.User.Theme ?? "light";

    public event Action? Changed;

    private DateTime Now => _clock.GetLocalNow().DateTime;

    public bool Can(string module, AppAction action) => Actor?.Can(module, action) == true;

    public bool Can(string permission) => Actor?.Can(permission) == true;

    public async Task SignInAsync(Actor actor)
    {
        Actor = actor;
        IsScreen = false;
        IsLocked = false;
        Policy = await _auth.GetPolicyAsync();
        Touch();
        await _store.SaveAsync(actor.User.Id, _lastActivity);
        Notify();
    }

    // Takes back the session of this browser tab after a page reload.
    public async Task<bool> TryResumeAsync()
    {
        var stored = await _store.LoadAsync();
        if (stored is not { } s)
            return false;
        var actor = await _auth.ResumeAsync(s.UserId, s.LastActivity);
        if (actor == null)
        {
            await _store.ClearAsync();
            return false;
        }
        Actor = actor;
        IsLocked = false;
        Policy = await _auth.GetPolicyAsync();
        Touch();
        await _store.SaveAsync(actor.User.Id, _lastActivity);
        // A reload of a remembered TV stays one.
        OnTvDevice = await _store.LoadDeviceAsync() is { } d && d.UserId == actor.User.Id;
        return true;
    }

    public async Task SignOutAsync()
    {
        if (Actor != null && !IsScreen)
            await _auth.LogoutAsync(Actor);
        IsScreen = false;
        Actor = null;
        IsLocked = false;
        await _store.ClearAsync();
        if (OnTvDevice)
            await _store.ForgetDeviceAsync();
        OnTvDevice = false;
        Notify();
    }

    public async Task<LoginResult> UnlockAsync(string password)
    {
        if (Actor == null)
            return new LoginResult(LoginStatus.InvalidCredentials);
        var result = await _auth.LoginAsync(Actor.Login, password);
        if (result.Status == LoginStatus.Success)
            await SignInAsync(result.Actor!);
        else if (result.Status is LoginStatus.Locked or LoginStatus.Disabled)
        {
            Actor = null;
            IsLocked = false;
            await _store.ClearAsync();
            Notify();
        }
        return result;
    }

    // Picks up changes an administrator made to this account or its role.
    public async Task RefreshAsync()
    {
        if (Actor == null || IsLocked || IsScreen)
            return;
        var fresh = await _auth.RefreshAsync(Actor);
        if (fresh == null)
        {
            Actor = null;
            await _store.ClearAsync();
            if (OnTvDevice)
                await _store.ForgetDeviceAsync();
            OnTvDevice = false;
            Notify();
            return;
        }
        // A remembered TV whose password was changed or reset: forgotten now,
        // not only at its next start.
        if (OnTvDevice && await _store.LoadDeviceAsync() is { } d && d.Stamp != AuthService.DeviceStamp(fresh.User))
        {
            await SignOutAsync();
            return;
        }
        await _store.SaveAsync(fresh.User.Id, _lastActivity);
        var changed = fresh.RoleNames != Actor.RoleNames || !fresh.Permissions.SameAs(Actor.Permissions)
                      || fresh.ScopeSummary != Actor.ScopeSummary || fresh.AccessKey != Actor.AccessKey;
        Actor = fresh;
        if (changed)
            Notify();
    }

    public async Task ToggleThemeAsync()
    {
        if (Actor == null || IsScreen)
            return;
        await _auth.SetThemeAsync(Actor, Actor.User.Theme == "dark" ? "light" : "dark");
        Notify();
    }

    public void Touch() => _lastActivity = Now;

    // Écran TV: a wall screen nobody clicks stays signed in while it shows
    // (kept in the tab's store too, so a reload after a lost connection
    // takes the session back).
    public async Task KeepAwakeAsync()
    {
        if (Actor == null || IsLocked || IsScreen)
            return;
        Touch();
        await _store.SaveAsync(Actor.User.Id, _lastActivity);
    }

    public void PasswordChanged() => Notify();

    private void CheckIdle()
    {
        if (Actor == null || IsLocked || IsScreen || Policy.SessionTimeoutMinutes <= 0)
            return;
        if (Now - _lastActivity < TimeSpan.FromMinutes(Policy.SessionTimeoutMinutes))
            return;
        IsLocked = true;
        _ = _auth.SessionLockedAsync(Actor);
        Notify();
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose() => _idleTimer.Dispose();
}
