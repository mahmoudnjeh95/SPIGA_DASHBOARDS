using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels.Slides;
using Xunit;

namespace Spiga.Tests;

// The wall TV: remembered on its device, the planned breaks shown as a pause,
// and the web wording of the production under way.
public class TvScreenTests
{
    // The browser's stores as the web host keeps them (tab + device).
    private sealed class MemoryStore : ISessionStore
    {
        public (int, DateTime)? Tab;
        public (int UserId, string Stamp)? Device;

        public Task SaveAsync(int userId, DateTime lastActivity) { Tab = (userId, lastActivity); return Task.CompletedTask; }
        public Task<(int UserId, DateTime LastActivity)?> LoadAsync() => Task.FromResult(Tab);
        public Task ClearAsync() { Tab = null; return Task.CompletedTask; }
        public bool CanRememberDevice => true;
        public Task RememberDeviceAsync(int userId, string stamp) { Device = (userId, stamp); return Task.CompletedTask; }
        public Task<(int UserId, string Stamp)?> LoadDeviceAsync() => Task.FromResult(Device);
        public Task ForgetDeviceAsync() { Device = null; return Task.CompletedTask; }
    }

    [Fact]
    public async Task A_remembered_tv_opens_again_without_password_until_it_signs_out()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var store = new MemoryStore();
        using (var first = new UserSession(app.Auth, app.Clock, store))
        {
            await first.SignInAsync(admin);
            await first.RememberDeviceAsync();
            Assert.True(first.OnTvDevice);
        }

        // TV turned off and on: the browser lost its tab, kept the device.
        store.Tab = null;
        using var next = new UserSession(app.Auth, app.Clock, store);
        Assert.False(await next.TryResumeAsync());
        Assert.True(await next.TryResumeDeviceAsync());
        Assert.True(next.OnTvDevice);
        Assert.Equal(admin.User.Id, next.Actor!.User.Id);
        Assert.Contains(await app.Audit.QueryAsync(new Spiga.Core.Audit.AuditQuery(DateTime.MinValue, DateTime.MaxValue, null, null, 100)), e => e.Details.Contains("Écran TV mémorisé"));

        // A reload of that tab stays a remembered TV.
        using (var reloaded = new UserSession(app.Auth, app.Clock, store))
        {
            Assert.True(await reloaded.TryResumeAsync());
            Assert.True(reloaded.OnTvDevice);
        }

        await next.SignOutAsync();
        Assert.Null(store.Device);
        using var after = new UserSession(app.Auth, app.Clock, store);
        Assert.False(await after.TryResumeDeviceAsync());
    }

    [Fact]
    public async Task Changing_the_password_ends_a_remembered_tv()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var stamp = AuthService.DeviceStamp(admin.User);
        Assert.NotNull(await app.Auth.ResumeDeviceAsync(admin.User.Id, stamp));
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, stamp[..31] + (stamp[^1] == '0' ? '1' : '0')));
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, ""));

        await app.Auth.ChangePasswordAsync(admin, TestApp.AdminPassword, "Another2026pass");
        Assert.Null(await app.Auth.ResumeDeviceAsync(admin.User.Id, stamp));

        // The device forgets a stamp that no longer opens.
        var store = new MemoryStore { Device = (admin.User.Id, stamp) };
        using var session = new UserSession(app.Auth, app.Clock, store);
        Assert.False(await session.TryResumeDeviceAsync());
        Assert.Null(store.Device);
    }

    [Fact]
    public void The_break_under_way_is_found_even_across_midnight()
    {
        var windows = BreakSchedule.DayWindows(new[]
        {
            new PlannedBreak { Start = new TimeSpan(18, 0, 0), DurationMinutes = 20 },
            new PlannedBreak { Start = new TimeSpan(23, 50, 0), DurationMinutes = 20 },
        });
        var day = new DateTime(2026, 12, 1);
        Assert.Equal(day.AddHours(18).AddMinutes(20), BreakSchedule.CurrentEnd(windows, day.AddHours(18).AddMinutes(17)));
        Assert.Null(BreakSchedule.CurrentEnd(windows, day.AddHours(18).AddMinutes(20)));
        Assert.Null(BreakSchedule.CurrentEnd(windows, day.AddHours(17).AddMinutes(59)));
        Assert.Equal(day.AddDays(1).AddMinutes(10), BreakSchedule.CurrentEnd(windows, day.AddDays(1).AddMinutes(5)));
    }

    [Fact]
    public void A_machine_still_in_a_break_is_paused_not_stopped()
    {
        var until = new DateTime(2026, 12, 1, 18, 20, 0);
        var paused = new MachineHeader("RIC1", "RIC A PC", "Pate", true, false, null, null, null) { BreakUntil = until };
        Assert.True(paused.OnBreak);
        Assert.False(paused.Stopped);
        Assert.Equal("is-planned", paused.State);
        Assert.Equal("Pause · jusqu'à 18:20", paused.StateText);

        // Running, or already a stop of its own: the break changes nothing.
        Assert.Equal("is-run", (paused with { Running = true }).State);
        var outside = paused with { BreakUntil = null };
        Assert.True(outside.Stopped);
        Assert.Equal("À l'arrêt", outside.StateText);
    }

    [Fact]
    public void The_web_production_line_has_no_product_name_nor_bag_count()
    {
        var production = new ProductionInfo
        {
            ProductionId = "RIC100000000106GR       01.12.2026-06:16:15",
            ProductName = "NOUVELLE PRODUCTION DU TEST",
            StartTime = DateTime.Now.Date.AddHours(6),
            TotalBags = 39284,
            BagsInTolerance = 39000,
            TargetNetWeight = 400,
        };
        var web = SlideText.Production(production, Array.Empty<ProductionBucket>(), web: true);
        Assert.DoesNotContain("NOUVELLE", web);
        Assert.DoesNotContain("sacs", web);
        Assert.Contains("400 g", web);
        Assert.Contains("conformes", web);
        Assert.Contains("NOUVELLE PRODUCTION DU TEST", SlideText.Production(production, Array.Empty<ProductionBucket>()));
    }
}
