using System.Data;
using System.Text.Json;
using Dapper;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// The day in progress and the state of the machines are read once for every
// screen and account (SharedReads), and again as soon as something is saved.
[Collection("OngoingStops")]
public sealed class SharedReadsTests : IDisposable
{
    // Counts the connections opened: one per read of the production database.
    private sealed class Counting(IDbConnectionFactory inner) : IDbConnectionFactory
    {
        private int _count;
        public int Count => _count;
        public bool Down { get; set; }
        public DatabaseProvider Provider => inner.Provider;
        public void Reset() => _count = 0;
        public IDbConnection CreateConnection()
        {
            Interlocked.Increment(ref _count);
            return Down ? throw new InvalidOperationException("down") : inner.CreateConnection();
        }
    }

    private static readonly DateTime Start = DateTime.Today.AddDays(-1);
    private readonly SnapshotDb _live = new();
    private readonly TestApp _app = new();
    private readonly AppSettings _settings = new() { DataStartDate = SnapshotDb.Day.AddDays(-10), PlannedBreaks = new() };
    private readonly Counting _factory;

    public SharedReadsTests()
    {
        _factory = new Counting(_live.Factory);
        using (var c = _live.Open())
            foreach (var line in new[] { "CC01", "PC01" })
                _live.Run(c, line, "000000000COUSCOUSFIN", 1000, 20, DateTime.Now.AddHours(-3), DateTime.Now, lots: false, stops: false);
        ProductionRepository.ClearDayCache();
    }

    public void Dispose()
    {
        ProductionRepository.ClearDayCache();
        _app.Dispose();
        _live.Dispose();
    }

    // A new repository for each screen, as ScopedData makes them.
    private ProductionRepository Screen(MachineAccess? access = null) => new(_factory, _app.AppData, _settings, access);

    private Task<List<ProductionBucket>> TodayAsync(ProductionRepository r)
        => r.GetLotsForMachinesAsync(new[] { "CC01", "PC01" }, DateTime.Now.Date.AddHours(-2), DateTime.Now.Date.AddHours(22));

    [Fact]
    public async Task Ten_more_screens_send_no_query()
    {
        await Screen().GetLatestStatusAsync("CC01");
        await TodayAsync(Screen());
        _factory.Reset();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await Screen().GetLatestStatusAsync("CC01");
            await Screen().GetLatestStatusAsync("PC01");
            await TodayAsync(Screen());
        }));
        // No query left: each new repository only looks up the name of its
        // database (TargetKey), which counts as one connection.
        Assert.Equal(30, _factory.Count);
    }

    [Fact]
    public async Task Machines_read_together_have_each_their_own_state()
    {
        var cc01 = (await Screen().GetLatestStatusAsync("CC01"))!;
        var pc01 = (await Screen().GetLatestStatusAsync("PC01"))!;
        Assert.Equal(("CC01", "PC01"), (cc01.MachineId, pc01.MachineId));
        Assert.StartsWith("CC01", cc01.CurrentProduction!.ProductionId);
        Assert.StartsWith("PC01", pc01.CurrentProduction!.ProductionId);
        Assert.True(cc01.IsConnected && cc01.BeltRunning);
    }

    [Fact]
    public async Task An_inactive_machine_still_has_its_state()
    {
        using (var c = _live.Open())
            c.Execute("UPDATE Machines SET IsActive = 0 WHERE MachineId = 'PC01'");
        Assert.True((await Screen().GetLatestStatusAsync("PC01"))!.IsConnected);
    }

    [Fact]
    public async Task What_another_account_read_stays_out_of_reach()
    {
        await Screen().GetLatestStatusAsync("PC01");
        await TodayAsync(Screen());
        var access = MachineAccess.Nothing();
        access.Set("couscous", (_, sector) => sector == "Couscous");
        Assert.Null(await Screen(access).GetLatestStatusAsync("PC01"));
        var lots = await TodayAsync(Screen(access));
        Assert.NotEmpty(lots);
        Assert.All(lots, l => Assert.Equal("CC01", l.MachineId));
    }

    [Fact]
    public async Task A_planned_stop_saved_shows_at_once()
    {
        // In a day still in progress, whatever the hour: a finished one (6 h
        // after midnight) is kept longer, on purpose (DayCacheFor).
        var now = DateTime.Now;
        var from = now.Hour < 6 ? now.Date.AddHours(-12) : now.Date;
        Assert.Equal(0, (await TodayAndNightAsync()).Sum(b => b.PlannedStopMinutes));
        await new PlanningRepository(_app.AppData, _live.Factory).SaveQualificationAsync(new StopQualification
        {
            MachineId = "CC01", StopStart = from, StopEnd = from.AddHours(1),
            ShiftDate = from.Date, ShiftId = 1, Team = "Equipe A", CauseCode = "NOPLAN",
        });
        Assert.True((await TodayAndNightAsync()).Sum(b => b.PlannedStopMinutes) > 0);

        Task<List<ProductionBucket>> TodayAndNightAsync() => Screen().GetLotsAsync("CC01", Start, DateTime.Today.AddDays(1));
    }

    [Fact]
    public async Task A_reader_changing_its_list_does_not_change_the_others()
    {
        var mine = await TodayAsync(Screen());
        var before = JsonSerializer.Serialize(mine);
        mine.Clear();
        Assert.Equal(before, JsonSerializer.Serialize(await TodayAsync(Screen())));
    }

    [Fact]
    public async Task A_failed_read_is_asked_again()
    {
        var repository = Screen();
        await repository.GetLatestStatusAsync("CC01");
        ProductionRepository.ClearDayCache();
        _factory.Down = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.GetLatestStatusAsync("CC01"));
        _factory.Down = false;
        Assert.NotNull(await repository.GetLatestStatusAsync("CC01"));
    }

    // A read longer than the time it is kept (slow server): the others wait
    // for it, and its result still serves afterwards.
    [Fact]
    public async Task A_slow_read_is_not_started_twice()
    {
        var reads = 0;
        var shared = new SharedReads<int>(TimeSpan.FromMilliseconds(400));
        async Task<int> Slow() { var n = Interlocked.Increment(ref reads); await Task.Delay(900); return n; }
        var first = shared.GetAsync("k", Slow);
        await Task.Delay(600);
        Assert.Equal(1, await shared.GetAsync("k", Slow));
        Assert.Equal(1, await first);
        Assert.Equal(1, await shared.GetAsync("k", Slow));
        await Task.Delay(500);
        Assert.Equal(2, await shared.GetAsync("k", Slow));
    }
}
