using System.Text.Json;
using Dapper;
using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.Tests;

// A machine set on a target that is not in Paramètres › Cadences: flagged,
// left out of the TRS and of the weight deviation until someone chooses the
// right one, then counted exactly as if it had been set on it.
// Clears the static day cache, as DayStoreTests: same collection, not in parallel.
[Collection("ProductionDayCache")]
public class TargetCheckTests
{
    private static readonly DateTime Day = SnapshotDb.Day;
    private static readonly DateTime WrongFrom = Day.AddHours(12);

    private static AppSettings Settings(params double[] pc01) => new()
    {
        DataStartDate = Day.AddDays(-10),
        PlannedBreaks = new(),
        NominalRates = (pc01.Length == 0 ? new[] { 400.0, 500.0 } : pc01)
            .Select(w => new NominalRateEntry { MachineId = "PC01", WeightGrams = w, RatePerMinute = 30, TareGrams = 4 })
            .Append(new NominalRateEntry { MachineId = "CC01", WeightGrams = 1000, RatePerMinute = 12 })
            .ToList(),
    };

    // PC01 runs at 500 g the whole day; its lots weigh ~504 g full.
    private static SnapshotDb Plant()
    {
        var live = new SnapshotDb();
        using var c = live.Open();
        var id = c.ExecuteScalar<string>("SELECT ID_produzione FROM produzione WHERE numero_linea = 'PC01' LIMIT 1");
        for (var t = Day.AddHours(-7); t <= Day.AddHours(30); t = t.AddHours(1))
            c.Execute("INSERT INTO lotto VALUES (@id, @t, 1500, 504)", new { id, t = SnapshotDb.Text(t) });
        return live;
    }

    private static void SetTarget(SnapshotDb live, int target, DateTime from, DateTime? to = null)
    {
        using var c = live.Open();
        c.Execute("UPDATE produzione SET peso_netto_impostato = @target WHERE numero_linea = 'PC01' AND tempo_fine >= @from AND tempo_fine < @to",
            new { target, from = SnapshotDb.Text(from), to = SnapshotDb.Text(to ?? Day.AddDays(30)) });
    }

    // What the packs weigh, full.
    private static void SetLots(SnapshotDb live, double weight, DateTime from, DateTime? to = null)
    {
        using var c = live.Open();
        c.Execute("UPDATE lotto SET media_effettiva = @weight WHERE ora_fine > @from AND ora_fine <= @to AND ID_produzione LIKE 'PC01%'",
            new { weight, from = SnapshotDb.Text(from), to = SnapshotDb.Text(to ?? Day.AddDays(30)) });
    }

    // The application database says when the check began (version 13).
    private static TestApp App(DateTime? since = null)
    {
        var app = new TestApp();
        using var c = app.AppData.CreateConnection();
        c.Execute("UPDATE SchemaVersion SET AppliedAt = @at WHERE Version = 13", new { at = since ?? Day.AddDays(-5) });
        ProductionRepository.ClearDayCache();
        return app;
    }

    private static ProductionRepository Repository(SnapshotDb live, TestApp app, AppSettings? settings = null)
        => new(live.Factory, app.AppData, settings ?? Settings());

    private static TargetCheckService Service(SnapshotDb live, TestApp app, AppSettings settings)
    {
        var repository = Repository(live, app, settings);
        return new TargetCheckService(live.Factory, app.Options, settings, new SettingsService(),
            new SharedSettingsSync(new SharedSettingsRepository(app.AppData, live.Factory), settings, new SettingsService()),
            new PlantData(repository, settings, new TeamScheduleService(settings), TimeProvider.System), app.Audit, TimeProvider.System,
            new ClientInfo { Workstation = "TEST-PC" });
    }

    private static string Figures(IEnumerable<ProductionBucket> buckets) => JsonSerializer.Serialize(buckets
        .OrderBy(b => b.StartTime).ThenBy(b => b.TargetNetWeight)
        .Select(b => new
        {
            b.StartTime, b.TargetNetWeight, b.TargetPending, b.TotalBags, b.BagsInTolerance, Observed = Math.Round(b.ObservedMinutes, 6),
            Run = Math.Round(b.RunMinutes, 6), b.NominalRate, Ideal = Math.Round(b.IdealMinutes, 6), Bags = b.WeighedBags,
            Sum = Math.Round(b.WeighedWeightSum, 3), Target = Math.Round(b.WeighedTargetSum, 3), Kg = Math.Round(b.ProductionKg, 6),
        }));

    private static KpiSummary Kpis(IReadOnlyCollection<ProductionBucket> lots)
        => KpiCalculator.Summarize(lots, KpiCalculator.AvailabilityPercent(lots));

    [Theory]
    [InlineData(BucketSize.Hour)]
    [InlineData(BucketSize.Day)]
    public async Task The_right_target_once_chosen_gives_the_figures_of_a_machine_well_set(BucketSize size)
    {
        using var live = Plant();
        using var app = App();
        var pc01 = new[] { "PC01" };
        var right = await Repository(live, app).GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);

        // Set on 10 g from 12:00 to 18:00, back to 500 g after.
        SetTarget(live, 10, WrongFrom, WrongFrom.AddHours(6));
        ProductionRepository.ClearDayCache();
        var repository = Repository(live, app);
        var wrong = await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        var pending = wrong.Where(b => b.TargetPending).ToList();
        Assert.NotEmpty(pending);
        Assert.All(pending, b => Assert.Equal(10, b.TargetNetWeight));
        // No deviation and no TRS against 10 g, the rest of the day untouched;
        // the weight made is the one measured, not bags x 10 g.
        var (good, hidden) = (Kpis(right), Kpis(wrong));
        Assert.Null(Kpis(pending).TrsPercent);
        Assert.Null(Kpis(pending).WeightDeviationPercent);
        Assert.Equal(good.WeightDeviationPercent, hidden.WeightDeviationPercent);
        Assert.Equal(good.TotalBags, hidden.TotalBags);
        Assert.True(hidden.PendingBags > 0);
        Assert.InRange(hidden.ProductionKg, good.ProductionKg, good.ProductionKg * 1.01);
        // One machine over the day: hidden until someone chooses.
        Assert.Null(KpiCalculator.HidePending(hidden, wrong).TrsPercent);
        Assert.Null(hidden.WeightDeviationPercent);

        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.Equal(("PC01", 10.0, WrongFrom, (DateTime?)WrongFrom.AddHours(6)), (run.MachineId, run.Received, run.Start, run.End));
        Assert.Equal(504, run.MeasuredWeight!.Value, 3);

        Assert.True(await repository.ChooseTargetAsync(run, 500, ChangeAuthor.Kiosk));
        Assert.False(await repository.ChooseTargetAsync(run, 400, ChangeAuthor.Kiosk));
        Assert.Empty(await repository.GetTargetRunsAsync());
        Assert.Equal(Figures(right), Figures(await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size)));

        // Cancelled: to be checked again.
        var choice = Assert.Single(await repository.GetTargetChoicesAsync(DateTime.Now.AddDays(-1)));
        Assert.Equal(WrongFrom.AddHours(6), choice.EndAt);
        Assert.True(await repository.CancelTargetChoiceAsync(choice, ChangeAuthor.Kiosk));
        Assert.Single(await repository.GetTargetRunsAsync());
        Assert.Equal(Figures(wrong), Figures(await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size)));
        // The production database is only read.
        using var c = live.Open();
        Assert.True(c.ExecuteScalar<long>("SELECT COUNT(*) FROM produzione WHERE peso_netto_impostato = 10") > 0);
    }

    // A choice is for one run: the same wrong target sent again is asked again.
    [Fact]
    public async Task A_choice_ends_with_the_run_it_was_made_for()
    {
        using var live = Plant();
        using var app = App();
        SetTarget(live, 10, Day.AddHours(2), Day.AddHours(5));
        SetTarget(live, 10, Day.AddHours(14), Day.AddHours(17));
        var repository = Repository(live, app);
        var runs = await repository.GetTargetRunsAsync();
        Assert.Equal(2, runs.Count);
        await repository.ChooseTargetAsync(runs.Single(r => r.Start == Day.AddHours(2)), 500, ChangeAuthor.Kiosk);

        Assert.Equal(Day.AddHours(14), Assert.Single(await repository.GetTargetRunsAsync()).Start);
        var lots = await repository.GetLotsAsync("PC01", Day, Day.AddDays(1));
        Assert.DoesNotContain(lots, b => b.TargetPending && b.StartTime < Day.AddHours(12));
        Assert.Contains(lots, b => b.TargetPending && b.StartTime == Day.AddHours(15));
    }

    [Fact]
    public async Task Accepted_targets_short_passages_and_the_time_before_the_check_are_left_alone()
    {
        using var live = Plant();
        using (var app = App())
        {
            // 505 g is within 5 % of 500 g; 250 g for 4 minutes only.
            SetTarget(live, 505, Day.AddHours(8));
            SetTarget(live, 250, Day.AddHours(20), Day.AddHours(20).AddMinutes(4));
            Assert.Empty(await Repository(live, app).GetTargetRunsAsync());
        }
        SetTarget(live, 10, Day.AddHours(2), Day.AddHours(5));
        using (var app = App(since: Day.AddHours(10)))
        {
            var repository = Repository(live, app);
            Assert.Empty(await repository.GetTargetRunsAsync());
            Assert.DoesNotContain(await repository.GetLotsAsync("PC01", Day, Day.AddHours(10)), b => b.TargetPending);
        }
    }

    // Already running when the check began: the true start is found, and a
    // target added to the list settles it without any choice.
    [Fact]
    public async Task A_run_going_on_is_shown_from_its_true_start_until_its_target_is_accepted()
    {
        using var live = Plant();
        SetLots(live, 252, WrongFrom);
        SetTarget(live, 250, WrongFrom);
        using var app = App(since: WrongFrom.AddHours(8));
        var settings = Settings();
        var repository = Repository(live, app, settings);
        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.Equal(WrongFrom, run.Start);
        Assert.True(run.Ongoing);

        settings.NominalRates = Settings(250, 400, 500).NominalRates;
        Assert.Empty(await repository.GetTargetRunsAsync());
    }

    [Fact]
    public async Task The_current_production_says_what_was_received()
    {
        using var live = new SnapshotDb();
        using var app = App(since: DateTime.Now.AddDays(-1));
        using (var c = live.Open())
        {
            c.Execute("DELETE FROM produzione WHERE numero_linea = 'PC01'");
            var start = DateTime.Now.AddMinutes(-40);
            var id = SnapshotDb.Production("PC01", "0000000000000PENNE05", start);
            for (var (t, tot) = (start.AddMinutes(1), 60); t <= DateTime.Now; t = t.AddMinutes(1), tot += 60)
                c.Execute(@"INSERT INTO produzione (ID_produzione, numero_linea, tempo_inizio, tempo_fine, terminata, codice_articolo, peso_netto_impostato,
                        totale_confezioni, confezioni_sotto_toll, confezioni_ok, confezioni_sopra_toll, confezioni_indeterminate, media_totale, espulsi_metal)
                    VALUES (@id, 'PC01', @start, @t, 0, '0000000000000PENNE05', 10, @tot, 0, @tot, 0, 0, 504, 0)",
                    new { id, start = SnapshotDb.Text(start), t = SnapshotDb.Text(t), tot });
        }
        var repository = Repository(live, app);
        var before = (await repository.GetLatestStatusAsync("PC01"))!.CurrentProduction!;
        Assert.True(before.TargetPending);
        Assert.Equal(10, before.TargetNetWeight);

        // No lot: weighed by the running average of this production.
        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.Equal(504, run.MeasuredWeight!.Value, 3);
        await repository.ChooseTargetAsync(run, 500, ChangeAuthor.Kiosk);
        var after = (await repository.GetLatestStatusAsync("PC01"))!.CurrentProduction!;
        Assert.False(after.TargetPending);
        Assert.Equal((500.0, (double?)10), (after.TargetNetWeight, after.ReceivedTarget));
        Assert.Equal(500, after.AvgWeight); // 504 g less the 4 g bag
        Assert.Empty(await repository.GetTargetRunsAsync());
    }

    [Theory]
    [InlineData(10, 504.0, 500.0, false)]   // RIC2, 9 December: the packs are 500 g ones
    [InlineData(250, 252.0, null, true)]    // PC01: the target is right, the list misses it
    [InlineData(250, 600.0, null, false)]   // close to nothing
    [InlineData(250, null, null, false)]
    public void The_packs_point_to_the_target(double received, double? measured, double? accepted, bool add)
        => Assert.Equal((accepted, add),
            TargetCheckService.Suggest(Settings(), "PC01", new TargetRun("PC01", received, Day, null) { MeasuredWeight = measured }));

    [Fact]
    public async Task A_chef_chooses_an_accepted_target_only_the_settings_right_adds_one()
    {
        using var live = Plant();
        using var app = App();
        SetTarget(live, 250, WrongFrom);
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef", "chef-equipe");
        var couscous = await app.UserAsync(admin, "chef.cc", "chef-equipe", TestApp.Sector(Sectors.Couscous));
        var reader = await app.UserAsync(admin, "direction", "direction");
        var settings = Settings();
        var service = Service(live, app, settings);

        // Seen by whoever sees the machine; chosen by the chef only.
        Assert.Empty(await service.AlertsAsync(couscous));
        Assert.False(Assert.Single(await service.AlertsAsync(reader)).CanChoose);
        var alert = Assert.Single(await service.AlertsAsync(chef));
        Assert.True(alert.CanChoose);
        Assert.False(alert.CanAdd);
        Assert.Equal(new[] { 400.0, 500.0 }, alert.Accepted);
        // « Mes machines » without it: not shown there.
        Assert.Empty(await service.AlertsAsync(admin, new[] { "CC01" }));

        await Assert.ThrowsAsync<AccessDeniedException>(() => service.ChooseAsync(reader, alert.Run.Key, 500));
        await Assert.ThrowsAsync<RuleViolationException>(() => service.ChooseAsync(couscous, alert.Run.Key, 500));
        await Assert.ThrowsAsync<RuleViolationException>(() => service.ChooseAsync(chef, alert.Run.Key, 250));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.AddAsync(chef, alert.Run.Key, 250, 100, 0));

        await service.ChooseAsync(chef, alert.Run.Key, 500);
        Assert.Empty(await service.AlertsAsync(chef));
        Assert.Contains(await app.AuditAsync(), e => e.Action == AuditActions.TargetChosen && e.Target == "PC01" && e.UserLogin == "chef");
        await Assert.ThrowsAsync<RuleViolationException>(() => service.ChooseAsync(chef, alert.Run.Key, 400));

        var row = Assert.Single(await service.RecentAsync(chef));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.CancelAsync(reader, row));
        await service.CancelAsync(chef, row);
        Assert.Single(await service.AlertsAsync(chef));
    }

    [Fact]
    public async Task An_added_target_is_saved_for_every_pc_and_settles_the_alert()
    {
        using var live = Plant();
        SetLots(live, 252, WrongFrom);
        using var app = App();
        SetTarget(live, 250, WrongFrom);
        var admin = await app.SetupAdminAsync();
        var settings = Settings();
        var service = Service(live, app, settings);
        var key = Assert.Single(await service.AlertsAsync(admin)).Run.Key;

        await Assert.ThrowsAsync<RuleViolationException>(() => service.AddAsync(admin, key, 250, 0, 0));
        await Assert.ThrowsAsync<RuleViolationException>(() => service.AddAsync(admin, key, 400, 100, 0));
        await service.AddAsync(admin, key, 250, 100, 3);
        Assert.Empty(await service.AlertsAsync(admin));
        // No correction was needed: the machine was well set.
        Assert.Empty(await service.RecentAsync(admin));

        // Another PC reads it from the application database.
        var other = new AppSettings();
        await new SharedSettingsSync(new SharedSettingsRepository(app.AppData, live.Factory), other, new SettingsService()).PullAsync();
        Assert.Equal(100, other.FindNominalRate("PC01", 250));
        Assert.Equal(3, other.FindTare("PC01", 250));
        Assert.Equal(30, other.FindNominalRate("PC01", 500));
    }

    // Adding the true target when the one received is wrong too.
    [Fact]
    public async Task An_added_target_other_than_the_one_received_is_also_chosen()
    {
        using var live = Plant();
        using var app = App();
        SetTarget(live, 10, WrongFrom);
        var admin = await app.SetupAdminAsync();
        var settings = Settings(400);
        var service = Service(live, app, settings);
        // 500 g before 12:00 is not accepted here either: two alerts.
        var alerts = await service.AlertsAsync(admin);
        await service.AddAsync(admin, alerts.Single(a => a.Run.Received == 10).Run.Key, 500, 30, 4);
        Assert.Empty(await service.AlertsAsync(admin));
        Assert.Equal((10.0, 500.0), (await service.RecentAsync(admin)).Select(r => (r.Choice.ReceivedTarget, r.Choice.ChosenTarget)).Single());
    }

    [Fact]
    public async Task The_slides_say_it_and_the_tv_too()
    {
        using var live = Plant();
        using var app = App();
        SetTarget(live, 250, WrongFrom);
        var admin = await app.SetupAdminAsync();
        var settings = Settings();
        var deck = new DashboardDeckService(live.Factory, app.Options, settings, new TeamScheduleService(settings), TimeProvider.System, app.Settings);
        var machines = await deck.MachinesAsync(admin);
        var status = await deck.StatusAsync(admin, machines, machines.Select(m => m.MachineId).ToList());
        Assert.Equal(1, status.TargetsToCheck);
        Assert.Equal("250 g", status.Groups.SelectMany(g => g.Tiles).Single(t => t.TargetCheck != null).TargetCheck!.Received);

        var slide = await deck.MachineAsync(admin, machines.Single(m => m.MachineId == "PC01"), DashboardPeriod.Day, null, null, new DashboardFilter());
        Assert.Equal("Cibles acceptées : 400 g et 500 g", slide.Header.TargetCheck!.AcceptedText);
    }

    // ---- a target of the list that is not the one of the packs ----

    // 400 g typed while the machine fills 500 g.
    [Theory]
    [InlineData(BucketSize.Hour)]
    [InlineData(BucketSize.Day)]
    public async Task A_wrong_target_of_the_list_is_told_by_the_packs(BucketSize size)
    {
        using var live = Plant();
        using var app = App();
        var pc01 = new[] { "PC01" };
        var right = await Repository(live, app).GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);

        SetTarget(live, 400, WrongFrom, WrongFrom.AddHours(6));
        ProductionRepository.ClearDayCache();
        var repository = Repository(live, app);
        var wrong = await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        Assert.All(wrong.Where(b => b.TargetPending), b => Assert.Equal(400, b.TargetNetWeight));
        Assert.DoesNotContain(wrong, b => b.TargetNetWeight == 400 && !b.TargetPending && b.TotalBags > 0);
        Assert.Equal(Kpis(right).WeightDeviationPercent!.Value, Kpis(wrong).WeightDeviationPercent!.Value, 6);
        Assert.Null(KpiCalculator.HidePending(Kpis(wrong), wrong).TrsPercent);

        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.True(run.ByWeight);
        Assert.Equal((400.0, (DateTime?)WrongFrom.AddHours(6)), (run.Received, run.End));
        Assert.InRange(run.Start, WrongFrom.AddMinutes(-2), WrongFrom);
        Assert.Equal(504, run.MeasuredWeight!.Value, 3);

        Assert.True(await repository.ChooseTargetAsync(run, 500, ChangeAuthor.Kiosk));
        Assert.False(await repository.ChooseTargetAsync(run, 400, ChangeAuthor.Kiosk));
        Assert.Empty(await repository.GetTargetRunsAsync());
        Assert.Equal(Figures(right), Figures(await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size)));

        // Cancelled: asked again, the same period.
        Assert.True(await repository.CancelTargetChoiceAsync(Assert.Single(await repository.GetTargetChoicesAsync(DateTime.Now.AddDays(-1))), ChangeAuthor.Kiosk));
        Assert.Equal(run.Key, Assert.Single(await repository.GetTargetRunsAsync()).Key);
        Assert.Equal(Figures(wrong), Figures(await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size)));
    }

    // The product changes, nobody touches the target: only the bags made
    // meanwhile are left out, then counted at the target chosen.
    [Theory]
    [InlineData(BucketSize.Hour)]
    [InlineData(BucketSize.Day)]
    public async Task Packs_that_change_without_the_target_are_cut_out_of_the_run(BucketSize size)
    {
        using var live = Plant();
        using var app = App();
        var pc01 = new[] { "PC01" };
        var before = await Repository(live, app).GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        SetLots(live, 404, WrongFrom, WrongFrom.AddHours(6));
        ProductionRepository.ClearDayCache();
        var repository = Repository(live, app);

        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.True(run.ByWeight);
        Assert.Equal((500.0, WrongFrom.AddSeconds(1), (DateTime?)WrongFrom.AddHours(6).AddSeconds(1)), (run.Received, run.Start, run.End));
        var pending = await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        Assert.Equal(before.Sum(b => b.TotalBags), pending.Sum(b => b.TotalBags));
        Assert.Equal(before.Sum(b => b.ObservedMinutes), pending.Sum(b => b.ObservedMinutes), 3);
        Assert.Equal(before.Sum(b => b.RunMinutes), pending.Sum(b => b.RunMinutes), 3);
        Assert.Equal(6 * 1500, pending.Where(b => b.TargetPending).Sum(b => b.WeighedBags));
        Assert.Equal(Kpis(before).WeightDeviationPercent!.Value, Kpis(pending).WeightDeviationPercent!.Value, 6);

        Assert.True(await repository.ChooseTargetAsync(run, 400, ChangeAuthor.Kiosk));
        var chosen = await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        Assert.DoesNotContain(chosen, b => b.TargetPending);
        Assert.Equal(before.Sum(b => b.TotalBags), chosen.Sum(b => b.TotalBags));
        Assert.Equal(6 * 1500, chosen.Where(b => b.TargetNetWeight == 400).Sum(b => b.WeighedBags));
        // 504 g on 500 g, 404 g on 400 g, the 4 g bag deducted: on target.
        Assert.Equal(0, Kpis(chosen).WeightDeviationPercent!.Value, 6);
    }

    // 400 g in the morning, 500 g in the afternoon: a normal day, no alert.
    // Then 400 g typed again with 500 g packs: only that part is left out.
    [Theory]
    [InlineData(BucketSize.Hour)]
    [InlineData(BucketSize.Day)]
    public async Task A_machine_may_run_several_targets_in_a_day(BucketSize size)
    {
        using var live = Plant();
        using var app = App();
        var pc01 = new[] { "PC01" };
        SetTarget(live, 400, Day.AddHours(6), Day.AddHours(12));
        SetLots(live, 404, Day.AddHours(6), Day.AddHours(12));
        var repository = Repository(live, app);
        Assert.Empty(await repository.GetTargetRunsAsync());
        var normal = await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        Assert.DoesNotContain(normal, b => b.TargetPending);
        Assert.Equal(new[] { 400.0, 500.0 }, normal.Where(b => b.TotalBags > 0).Select(b => b.TargetNetWeight).Distinct().Order());

        SetTarget(live, 400, Day.AddHours(18), Day.AddHours(22));
        ProductionRepository.ClearDayCache();
        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.Equal((true, 400.0, (DateTime?)Day.AddHours(22)), (run.ByWeight, run.Received, run.End));
        var wrong = await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size);
        // The morning at 400 g still counts as it did.
        Assert.Equal(normal.Where(b => b.TargetNetWeight == 400).Sum(b => b.TotalBags),
            wrong.Where(b => b is { TargetNetWeight: 400, TargetPending: false }).Sum(b => b.TotalBags));
        await repository.ChooseTargetAsync(run, 500, ChangeAuthor.Kiosk);
        Assert.Equal(Figures(normal), Figures(await repository.GetLotsForMachinesAsync(pc01, Day, Day.AddDays(1), size)));
    }

    // « The target is right »: the figures of before, not asked again.
    [Fact]
    public async Task A_target_confirmed_counts_as_it_is()
    {
        using var live = Plant();
        using var app = App();
        SetLots(live, 404, WrongFrom);
        using (var off = new TestApp())
        {
            using (var c = off.AppData.CreateConnection())
                c.Execute("DELETE FROM SchemaVersion WHERE Version = 13");
            ProductionRepository.ClearDayCache();
            var plain = await Repository(live, off).GetLotsAsync("PC01", Day, Day.AddDays(1));
            ProductionRepository.ClearDayCache();
            var repository = Repository(live, app);
            await repository.ChooseTargetAsync(Assert.Single(await repository.GetTargetRunsAsync()), 500, ChangeAuthor.Kiosk);
            ProductionRepository.ClearDayCache();
            Assert.Empty(await repository.GetTargetRunsAsync());
            Assert.True(Assert.Single(await repository.GetTargetChoicesAsync(DateTime.Now.AddDays(-1))).Confirmed);
            Assert.Equal(Figures(plain), Figures(await repository.GetLotsAsync("PC01", Day, Day.AddDays(1))));
        }
    }

    [Fact]
    public async Task A_few_lots_or_a_small_gap_raise_nothing()
    {
        using var live = Plant();
        using var app = App();
        // Two lots at a change, then a correct one; later, all 8 % heavy.
        SetLots(live, 404, Day.AddHours(3), Day.AddHours(5));
        SetLots(live, 544, Day.AddHours(10), Day.AddHours(20));
        // Two off lots, one of them written twice (a StatsViewer restart).
        SetLots(live, 404, Day.AddHours(22), Day.AddHours(24));
        using (var c = live.Open())
            c.Execute("INSERT INTO lotto SELECT * FROM lotto WHERE ora_fine = @t", new { t = SnapshotDb.Text(Day.AddHours(24)) });
        Assert.Empty(await Repository(live, app).GetTargetRunsAsync());
    }

    // RIC1 stores no lot: weighed from its running average.
    [Fact]
    public async Task A_line_without_lots_is_weighed_by_its_running_average()
    {
        using var live = Plant();
        using var app = App();
        using (var c = live.Open())
            c.Execute("DELETE FROM lotto WHERE ID_produzione LIKE 'PC01%'");
        var repository = Repository(live, app);
        Assert.Empty(await repository.GetTargetRunsAsync());
        SetTarget(live, 400, WrongFrom);
        ProductionRepository.ClearDayCache();
        var run = Assert.Single(await repository.GetTargetRunsAsync());
        Assert.True(run is { ByWeight: true, Received: 400, Ongoing: true });
        Assert.Equal(505, run.MeasuredWeight!.Value, 1);
    }

    // Corrected in the production database, or the list changed: it goes away.
    [Fact]
    public async Task An_alert_no_longer_true_goes_away()
    {
        using var live = Plant();
        using var app = App();
        SetTarget(live, 400, WrongFrom);
        var repository = Repository(live, app);
        Assert.Single(await repository.GetTargetRunsAsync());
        SetTarget(live, 500, WrongFrom);
        ProductionRepository.ClearDayCache();
        Assert.Empty(await repository.GetTargetRunsAsync());
        Assert.DoesNotContain(await repository.GetLotsAsync("PC01", Day, Day.AddDays(1)), b => b.TargetPending);
    }

    [Fact]
    public async Task The_chef_sees_what_the_packs_weigh_and_chooses()
    {
        using var live = Plant();
        using var app = App();
        SetTarget(live, 400, WrongFrom);
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef", "chef-equipe");
        var settings = Settings();
        var service = Service(live, app, settings);
        var alert = Assert.Single(await service.AlertsAsync(chef));
        Assert.EndsWith("cible 400 g, mais les paquets pèsent 504 g", alert.Title);
        Assert.Equal((500.0, false), (alert.Suggested!.Value, alert.SuggestAdd));

        var deck = new DashboardDeckService(live.Factory, app.Options, settings, new TeamScheduleService(settings), TimeProvider.System, app.Settings);
        var machine = (await deck.MachinesAsync(admin)).Single(m => m.MachineId == "PC01");
        var header = (await deck.MachineAsync(admin, machine, DashboardPeriod.Day, null, null, new DashboardFilter())).Header;
        Assert.Equal("Les paquets pèsent 504 g", header.TargetCheck!.Reason);

        await service.ChooseAsync(chef, alert.Run.Key, 500);
        Assert.Empty(await service.AlertsAsync(chef));
        var audit = Assert.Single(await app.AuditAsync(), e => e.Action == AuditActions.TargetChosen);
        Assert.Equal("400 g reçue, paquets de 504 g", audit.OldValue);

        // Nothing in the list close to the packs: one is to be added.
        await service.CancelAsync(chef, Assert.Single(await service.RecentAsync(chef)));
        SetLots(live, 804, WrongFrom);
        DashboardDeckService.ForgetFigures();
        alert = Assert.Single(await service.AlertsAsync(admin));
        Assert.Equal((null, true), (alert.Suggested, alert.SuggestAdd));
        await service.AddAsync(admin, alert.Run.Key, 800, 60, 4);
        Assert.Empty(await service.AlertsAsync(admin));
        Assert.Equal(800, Assert.Single(await service.RecentAsync(admin)).Choice.ChosenTarget);
    }

    // A database older than the check (PC updated before the server): the
    // figures as before, nothing flagged.
    [Fact]
    public async Task Without_the_new_table_nothing_changes()
    {
        using var live = Plant();
        using var app = new TestApp();
        using (var c = app.AppData.CreateConnection())
            c.Execute("DROP TABLE TargetChoices; DELETE FROM SchemaVersion WHERE Version = 13");
        ProductionRepository.ClearDayCache();
        SetTarget(live, 250, WrongFrom);
        var repository = Repository(live, app);
        Assert.Empty(await repository.GetTargetRunsAsync());
        Assert.DoesNotContain(await repository.GetLotsAsync("PC01", Day, Day.AddDays(1)), b => b.TargetPending);
    }
}
