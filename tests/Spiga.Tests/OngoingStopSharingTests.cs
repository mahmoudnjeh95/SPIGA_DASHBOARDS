using Dapper;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// The list of stops in progress is static: these tests run alone.
[CollectionDefinition("OngoingStops", DisableParallelization = true)]
public class OngoingStopsCollection;

// One list of stops in progress is shared by every account: whoever has it
// read, nobody loses a stop, and nobody sees a machine outside their scope.
[Collection("OngoingStops")]
public sealed class OngoingStopSharingTests : IDisposable
{
    private readonly SnapshotDb _live = new();
    private readonly TestApp _app = new();
    private readonly AppSettings _settings = new() { DataStartDate = SnapshotDb.Day.AddDays(-10), PlannedBreaks = new() };

    // CC01 and PC01 send data up to now, their counter still for an hour.
    public OngoingStopSharingTests()
    {
        ProductionRepository.ClearDayCache();
        OngoingStopService.ExpireCache();
        using var c = _live.Open();
        var now = DateTime.Now;
        Snapshots(c, "CC01", now.AddHours(-2), now.AddHours(-1), now);
        Snapshots(c, "PC01", now.AddHours(-2), now.AddHours(-1), now);
    }

    public void Dispose()
    {
        OngoingStopService.ExpireCache();
        _app.Dispose();
        _live.Dispose();
    }

    private static void Snapshots(Microsoft.Data.Sqlite.SqliteConnection c, string line, DateTime start, DateTime stop, DateTime end)
    {
        const string article = "000000000COUSCOUSFIN";
        var tot = 0;
        for (var t = start.AddMinutes(2); t <= end; t = t.AddMinutes(2))
        {
            if (t <= stop)
                tot += 20;
            c.Execute(@"INSERT INTO produzione (ID_produzione, numero_linea, tempo_inizio, tempo_fine, terminata, codice_articolo, operatore, turno, linea_produzione,
                    peso_netto_impostato, totale_confezioni, confezioni_sotto_toll, confezioni_ok, confezioni_sopra_toll, confezioni_indeterminate, media_totale, espulsi_metal)
                VALUES (@id, @line, @start, @t, 0, @article, '', 0, @line, 1000, @tot, 0, @tot, 0, 0, 1010, 0)",
                new { id = SnapshotDb.Production(line, article, start), line, start = SnapshotDb.Text(start), t = SnapshotDb.Text(t), article, tot });
        }
    }

    private ProductionRepository Everyone() => new(_live.Factory, _app.AppData, _settings);

    private ProductionRepository Only(string sector)
    {
        var access = MachineAccess.Nothing();
        access.Set(sector, (_, s) => s == sector);
        return new ProductionRepository(_live.Factory, _app.AppData, _settings, access);
    }

    private async Task<string> StopsAsync(ProductionRepository repository)
        => string.Join(",", (await OngoingStopService.GetAsync(repository, _settings)).Keys.Order());

    [Fact]
    public async Task A_limited_account_reading_first_does_not_hide_the_other_machines()
    {
        Assert.Equal("CC01", await StopsAsync(Only("Couscous")));
        Assert.Equal("CC01,PC01", await StopsAsync(Everyone()));
        Assert.Equal("PC01", await StopsAsync(Only("Pate courte")));
    }

    [Fact]
    public async Task A_limited_account_does_not_get_the_stops_read_for_another()
    {
        Assert.Equal("CC01,PC01", await StopsAsync(Everyone()));
        Assert.Equal("CC01", await StopsAsync(Only("Couscous")));
    }

    [Fact]
    public async Task A_line_out_of_an_accounts_scope_is_not_announced_as_producing_again()
    {
        var stops = await OngoingStopService.GetAsync(Everyone(), _settings);
        Assert.False(stops["PC01"].IsSilent);
        OngoingStopService.ExpireCache();
        await StopsAsync(Only("Couscous"));
        Assert.Null(OngoingStopService.RecentRecovery("PC01"));
    }
}
