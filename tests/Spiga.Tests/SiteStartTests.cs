using System.Data.Common;
using Spiga.Data;
using Spiga.UI.Services;
using Xunit;

namespace Spiga.Tests;

// The web site starting before SQL Server is ready (restart of the server).
public class SiteStartTests
{
    private sealed class NoServer() : DbException("SQL Server introuvable");

    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Database_there_ready_at_once_and_prepared_once()
    {
        var tries = 0;
        var start = new SiteStart(() => { tries++; return Task.CompletedTask; }, Retry);
        Assert.False(start.IsReady);
        await start.BeginAsync(Patience, default);
        Assert.True(start.IsReady);
        await Task.Delay(100);
        Assert.Equal(1, tries);
    }

    [Fact]
    public async Task Database_late_the_site_starts_and_becomes_ready_by_itself()
    {
        var there = false;
        var tries = 0;
        var start = new SiteStart(() =>
        {
            Interlocked.Increment(ref tries);
            return Volatile.Read(ref there) ? Task.CompletedTask : Task.FromException(new NoServer());
        }, Retry);

        await start.BeginAsync(Patience, default).WaitAsync(Limit);
        Assert.False(start.IsReady);
        while (Volatile.Read(ref tries) < 4)
            await Task.Delay(10).WaitAsync(Limit);
        Assert.False(start.IsReady);

        Volatile.Write(ref there, true);
        await start.WhenReadyAsync(default).WaitAsync(Limit);
        Assert.True(start.IsReady);
        var done = tries;
        await Task.Delay(100);
        Assert.Equal(done, tries);
    }

    [Fact]
    public async Task Database_silent_the_site_does_not_wait_past_its_patience()
    {
        var answer = new TaskCompletionSource();
        var tries = 0;
        var start = new SiteStart(() => { tries++; return answer.Task; }, Retry);
        await start.BeginAsync(TimeSpan.FromMilliseconds(50), default).WaitAsync(Limit);
        Assert.False(start.IsReady);
        // The first try goes on: no second one beside it.
        answer.SetResult();
        await start.WhenReadyAsync(default).WaitAsync(Limit);
        Assert.Equal(1, tries);
    }

    [Fact]
    public async Task Tables_to_update_still_stop_the_start()
    {
        var start = new SiteStart(() => Task.FromException(new SchemaUpdateRequiredException("version 17 demandée")), Retry);
        await Assert.ThrowsAsync<SchemaUpdateRequiredException>(() => start.BeginAsync(Patience, default));
        Assert.False(start.IsReady);
    }

    [Fact]
    public async Task Site_stopped_no_more_tries()
    {
        using var stop = new CancellationTokenSource();
        var tries = 0;
        var start = new SiteStart(() => { Interlocked.Increment(ref tries); return Task.FromException(new NoServer()); }, Retry);
        await start.BeginAsync(Patience, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WhenReadyAsync(stop.Token));
        await Task.Delay(100);
        var after = Volatile.Read(ref tries);
        await Task.Delay(150);
        Assert.Equal(after, Volatile.Read(ref tries));
        Assert.False(start.IsReady);
    }
}
