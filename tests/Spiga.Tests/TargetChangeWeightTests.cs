using Dapper;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// media_totale averages every bag since the production started: once the
// operator changes the target inside the production (PL03, 24/11/2026: 500 g
// -> 400 g, no new production) it mixes both targets and must not be shown
// as the line's weight (it read 501 g on a 400 g target).
// Clears the static day cache, as DayStoreTests: same collection, not in parallel.
[Collection("ProductionDayCache")]
public class TargetChangeWeightTests
{
    private static AppSettings Settings() => new() { DataStartDate = SnapshotDb.Day.AddDays(-10), PlannedBreaks = new() };

    [Fact]
    public async Task Running_average_is_dropped_from_the_hour_the_target_changed()
    {
        using var live = new SnapshotDb();
        using var app = new TestApp();
        ProductionRepository.ClearDayCache();
        var day = SnapshotDb.Day;
        // PC01 has no lots: its weight comes from media_totale (505 g on 500 g).
        // From 12:30 its target reads 400 g, the average still ~505 g.
        using (var c = live.Open())
            c.Execute("UPDATE produzione SET peso_netto_impostato = 400 WHERE numero_linea = 'PC01' AND tempo_fine >= @t",
                new { t = SnapshotDb.Text(day.AddHours(12).AddMinutes(30)) });

        foreach (var pass in new[] { "read", "stored" })
        {
            var repository = new ProductionRepository(live.Factory, app.AppData, Settings());
            var buckets = await repository.GetLotsAsync("PC01", day, day.AddDays(1));
            var before = buckets.Where(b => b.StartTime < day.AddHours(12)).ToList();
            var after = buckets.Where(b => b.StartTime >= day.AddHours(12)).ToList();
            Assert.NotEmpty(before);
            Assert.NotEmpty(after);
            Assert.All(before.Where(b => b.TotalBags > 0), b => Assert.NotEmpty(b.WeightParts));
            Assert.All(after, b => Assert.Empty(b.WeightParts));
            // Bags are still counted: only the weight is left out.
            Assert.True(after.Sum(b => b.TotalBags) > 0, pass);
        }
    }

    [Fact]
    public async Task Lines_with_an_unchanged_target_keep_the_running_average()
    {
        using var live = new SnapshotDb();
        using var app = new TestApp();
        ProductionRepository.ClearDayCache();
        var repository = new ProductionRepository(live.Factory, app.AppData, Settings());
        var day = SnapshotDb.Day;
        var buckets = await repository.GetLotsAsync("PC01", day, day.AddDays(1));
        Assert.All(buckets.Where(b => b.TotalBags > 0), b => Assert.NotEmpty(b.WeightParts));
    }

    [Fact]
    public async Task Current_production_shows_no_average_after_a_target_change()
    {
        using var live = new SnapshotDb();
        using var app = new TestApp();
        var now = DateTime.Now;
        var start = now.AddMinutes(-40);
        using (var c = live.Open())
        {
            c.Execute("INSERT INTO Machines VALUES ('PL03','STV 3 PL','','Pate longue','',1), ('PL02','STV 4 PL','','Pate longue','',1)");
            // PL03 set from 500 g to 400 g 10 minutes ago; PL02 stays at 500 g.
            foreach (var (line, changeAt) in new[] { ("PL03", now.AddMinutes(-10)), ("PL02", now.AddDays(1)) })
            {
                var id = SnapshotDb.Production(line, "00000000NOUVELLEPROD", start);
                var tot = 0;
                for (var t = start.AddMinutes(1); t <= now; t = t.AddMinutes(1))
                {
                    tot += 60;
                    c.Execute(@"INSERT INTO produzione (ID_produzione, numero_linea, tempo_inizio, tempo_fine, terminata, codice_articolo, peso_netto_impostato,
                            totale_confezioni, confezioni_sotto_toll, confezioni_ok, confezioni_sopra_toll, confezioni_indeterminate, media_totale, espulsi_metal)
                        VALUES (@id, @line, @start, @t, 0, '00000000NOUVELLEPROD', @target, @tot, 0, @tot, 0, 0, 500.1, 0)",
                        new { id, line, start = SnapshotDb.Text(start), t = SnapshotDb.Text(t), target = t >= changeAt ? 400 : 500, tot });
                }
            }
        }

        var repository = new ProductionRepository(live.Factory, app.AppData, Settings());
        var pl03 = await repository.GetLatestStatusAsync("PL03");
        var pl02 = await repository.GetLatestStatusAsync("PL02");
        Assert.Equal(400, pl03!.CurrentProduction!.TargetNetWeight);
        Assert.Null(pl03.CurrentProduction.AvgWeight);
        Assert.NotNull(pl02!.CurrentProduction!.AvgWeight);
    }
}
