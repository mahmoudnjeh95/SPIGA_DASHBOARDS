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
    private TaskCompletionSource? _unlocked;

    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    // How long before the lock the user is warned (half the inactivity time
    // when that time is very short).
    public static readonly TimeSpan WarningTime = TimeSpan.FromSeconds(60);

    public UserSession(AuthService auth, TimeProvider clock, ISessionStore store)
    {
        _auth = auth;
        _clock = clock;
        _store = store;
        _idleTimer = new Timer(_ => CheckIdle(), null, CheckEvery, CheckEvery);
    }

    public Actor? Actor { get; private set; }
    public bool IsLocked { get; private set; }

    // The lock comes within WarningTime: LockWarning offers to stay.
    public bool IsLockWarning { get; private set; }
    public TimeSpan TimeBeforeLock => _lastActivity + Timeout - Now;
    private TimeSpan Timeout => TimeSpan.FromMinutes(Policy.SessionTimeoutMinutes);

    // Changes when the rights are not the same after an unlock as before the
    // lock: the screens kept under the lock are then built again (Routes).
    public int Generation { get; private set; }

    // The tab was reloaded too late (or while locked): its sign-in is over.
    // The next person must not land on the address left there.
    public bool ResumeRefused { get; private set; }

    // A hall screen (kiosk PC, TV window): the dashboard shown without
    // sign-in, under ScreenAccount (read only, whole plant). Never locked,
    // never written to the tab's store or the sign-in journal.
    public bool IsScreen { get; private set; }

    public void EnterScreen(Actor screen)
    {
        Actor = screen;
        IsScreen = true;
        SetLocked(false);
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
        var policy = await _auth.GetPolicyAsync();
        if (Actor is { } before && before.User.Id == actor.User.Id && !SameRights(before, actor))
            Generation++;
        Actor = actor;
        IsScreen = false;
        Policy = policy;
        MarkActive();
        SetLocked(false);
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
            ResumeRefused = true;
            await _store.ClearAsync();
            return false;
        }
        Policy = await _auth.GetPolicyAsync();
        MarkActive();
        Actor = actor;
        IsLocked = false;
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
        SetLocked(false);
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
            SetLocked(false);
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
        // Signed out or locked while the account was read: nothing to apply,
        // and the sign-in just taken out of the tab is not written back.
        if (Actor == null || IsLocked)
            return;
        await _store.SaveAsync(fresh.User.Id, _lastActivity);
        if (Actor == null || IsLocked)
            return;
        var changed = !SameRights(fresh, Actor);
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

    private static bool SameRights(Actor a, Actor b)
        => a.RoleNames == b.RoleNames && a.Permissions.SameAs(b.Permissions)
           && a.ScopeSummary == b.ScopeSummary && a.AccessKey == b.AccessKey;

    // A click or a key. Too late (a PC that slept, a check not run yet): it
    // locks instead of giving the session back to whoever is there.
    public void Touch()
    {
        if (IsLocked)
            return;
        if (CanLock && TimeBeforeLock <= TimeSpan.Zero)
        {
            CheckIdle();
            return;
        }
        MarkActive();
        if (!IsLockWarning)
            return;
        IsLockWarning = false;
        Notify();
    }

    private void MarkActive() => _lastActivity = Now;

    private bool CanLock => Actor != null && !IsLocked && !IsScreen && Policy.SessionTimeoutMinutes > 0;

    // Once unlocked, or signed out (Actor is then null).
    public Task WhenUnlockedAsync()
        => IsLocked ? (_unlocked ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;

    private void SetLocked(bool locked)
    {
        IsLocked = locked;
        IsLockWarning = false;
        if (locked)
            return;
        var waiting = _unlocked;
        _unlocked = null;
        waiting?.TrySetResult();
    }

    // Locked: the sign-in kept in the tab is marked as over, so a reload asks
    // for the password whatever happens to the inactivity time meanwhile.
    public Task EndStoredSessionAsync()
        => Actor is { } actor && IsLocked ? _store.SaveAsync(actor.User.Id, DateTime.MinValue) : Task.CompletedTask;

    // Écran TV: a wall screen nobody clicks stays signed in while it shows
    // (kept in the tab's store too, so a reload after a lost connection
    // takes the session back).
    public async Task KeepAwakeAsync()
    {
        if (Actor == null || IsLocked || IsScreen)
            return;
        MarkActive();
        IsLockWarning = false;
        await _store.SaveAsync(Actor.User.Id, _lastActivity);
    }

    public void PasswordChanged() => Notify();

    // Now rather than at the next check (the countdown of LockWarning is over).
    public void CheckInactivity() => CheckIdle();

    private void CheckIdle()
    {
        if (Actor is not { } actor || !CanLock)
            return;
        var left = TimeBeforeLock;
        if (left <= TimeSpan.Zero)
        {
            SetLocked(true);
            _ = _auth.SessionLockedAsync(actor);
            Notify();
            return;
        }
        var warn = left <= (Timeout / 2 < WarningTime ? Timeout / 2 : WarningTime);
        if (warn == IsLockWarning)
            return;
        IsLockWarning = warn;
        Notify();
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose() => _idleTimer.Dispose();
}
