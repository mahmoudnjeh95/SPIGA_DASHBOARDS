using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// The local copy of stats (tools\stats-live): the same rows as the source
// whatever happens there, and read by the screens only when it can be trusted.
[Collection("OngoingStops")]
public sealed class StatsLiveCopyTests : IDisposable
{
    private sealed class Db : IDbConnectionFactory, IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"spiga-copy-{Guid.NewGuid():N}.db");
        public bool Down { get; set; }
        public int Opened { get; private set; }
        public DatabaseProvider Provider => DatabaseProvider.Sqlite;
        public IDbConnection CreateConnection()
        {
            Opened++;
            return Down ? throw new InvalidOperationException("injoignable") : new SqliteConnection($"Data Source={_path}");
        }
        public void Execute(string sql, object? args = null)
        {
            using var c = new SqliteConnection($"Data Source={_path}");
            c.Execute(sql, args);
        }
        public string Rows(string sql)
        {
            using var c = new SqliteConnection($"Data Source={_path}");
            return JsonSerializer.Serialize(c.Query(sql));
        }
        public void Dispose()
        {
            SqliteFiles.Release(_path);
            try { File.Delete(_path); } catch (IOException) { }
        }
    }

    private sealed class Watch : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override long GetTimestamp() => TimeProvider.System.GetTimestamp() + (long)(Ahead.TotalSeconds * TimestampFrequency);
    }

    private const string Schema = @"
        CREATE TABLE Machines (MachineId TEXT PRIMARY KEY, MachineName TEXT, MachineType TEXT, Sector TEXT, IPAddress TEXT, IsActive INTEGER);
        CREATE TABLE Products (ProductId INTEGER PRIMARY KEY, Code TEXT, ProductName TEXT, TargetWeightGrams REAL, PackagingSize TEXT, NominalRatePerMinute REAL);
        CREATE TABLE produzione (progressivo INTEGER PRIMARY KEY, ID_produzione TEXT, numero_linea TEXT, tempo_inizio TEXT, tempo_fine TEXT, terminata INTEGER,
            codice_articolo TEXT, operatore TEXT, turno INTEGER, linea_produzione TEXT, peso_netto_impostato INTEGER, peso_max_registrato REAL, peso_min_registrato REAL,
            totale_confezioni INTEGER, confezioni_sotto_toll INTEGER, confezioni_ok INTEGER, confezioni_sopra_toll INTEGER, confezioni_indeterminate INTEGER,
            media_totale REAL, deviazione_std REAL, espulsi_metal INTEGER);
        CREATE TABLE lotto (ID_lotto INTEGER PRIMARY KEY, ID_produzione TEXT, ora_inizio TEXT, ora_fine TEXT, progressivo_lotto INTEGER, dimensione INTEGER, soglia_TU1 REAL,
            campioni_controllo_toll INTEGER, campioni_controllo_media INTEGER, conf_minori_TU1 INTEGER, deviazione_std REAL, media_effettiva REAL, media_corretta REAL,
            lotto_conforme INTEGER, flag_media_corretta INTEGER, flag_non_conformita INTEGER, completo INTEGER);";

    private const string All = "SELECT * FROM produzione ORDER BY progressivo", AllLots = "SELECT * FROM lotto ORDER BY ID_lotto", AllMachines = "SELECT * FROM Machines ORDER BY MachineId";

    private static readonly DateTime Now = DateTime.Now;
    private readonly Db _source = new(), _copy = new();
    private readonly Watch _watch = new();
    private readonly StatsLiveStatus _status;
    private int _id;

    public StatsLiveCopyTests()
    {
        _status = new StatsLiveStatus(_watch);
        _source.Execute(Schema);
        _copy.Execute(Schema + @"
            CREATE TABLE CopyInfo (Id INTEGER PRIMARY KEY, Ready INTEGER, CopiedAt TEXT, FullCompareAt TEXT);
            INSERT INTO CopyInfo VALUES (1, 0, NULL, NULL);
            CREATE TABLE CopyChecks (Id INTEGER PRIMARY KEY, At TEXT, FromDay TEXT, Days INTEGER, SourceRows INTEGER, Differences INTEGER, KeptDays INTEGER, Detail TEXT);");
        _source.Execute("INSERT INTO Machines VALUES ('CC01', 'Contrôle CC01', 'CC', 'Couscous', '', 1), ('PC01', 'Peseuse PC01', 'PC', 'Pate courte', '', 1)");
        _source.Execute("INSERT INTO Products VALUES (1, '000000000COUSCOUSFIN', 'Couscous fin', 1000, '', 12)");
        foreach (var line in new[] { "CC01", "PC01" })
            foreach (var age in new[] { TimeSpan.FromDays(40), TimeSpan.FromDays(12), TimeSpan.FromDays(1), TimeSpan.FromHours(3) })
                for (var i = 0; i < 20; i++)
                    Snapshot(line, Now - age + TimeSpan.FromMinutes(2 * i), 20 * (i + 1));
        Lot(Now.AddDays(-12));
        Lot(Now.AddHours(-3));
    }

    public void Dispose()
    {
        ProductionRepository.ClearDayCache();
        _source.Dispose();
        _copy.Dispose();
    }

    private int Snapshot(string line, DateTime at, int total)
    {
        var start = Now.AddDays(-50);
        _source.Execute(@"INSERT INTO produzione VALUES (@id, @production, @line, @start, @at, 0, '000000000COUSCOUSFIN', '', 0, @line, 1000, 1100, 900, @total, 0, @total, 0, 0, 1010.5, 3.2, 0)",
            new { id = ++_id, production = SnapshotDb.Production(line, "000000000COUSCOUSFIN", start), line, start = SnapshotDb.Text(start), at = SnapshotDb.Text(at), total });
        return _id;
    }

    private void Lot(DateTime end) => _source.Execute(
        "INSERT INTO lotto VALUES (@id, 'CC01', @start, @end, 1, 1000, 1, 0, 0, 0, 1.5, 1004.5, 1004.5, 1, 0, 0, 1)",
        new { id = ++_id, start = SnapshotDb.Text(end.AddHours(-1)), end = SnapshotDb.Text(end) });

    // A new copier, as after a restart of the site: its first pass compares the last days.
    private StatsLiveCopy Copier() => new(_source, _copy, _status, _watch);

    private async Task AssertSameAsync(StatsLiveCopy copier)
    {
        Assert.True(await copier.PassAsync());
        Assert.Null(_status.Error);
        Assert.Equal(_source.Rows(All), _copy.Rows(All));
        Assert.Equal(_source.Rows(AllLots), _copy.Rows(AllLots));
        Assert.Equal(_source.Rows(AllMachines), _copy.Rows(AllMachines));
    }

    private int LastDifferences()
    {
        using var c = _copy.CreateConnection();
        return c.ExecuteScalar<int>("SELECT Differences FROM CopyChecks ORDER BY Id DESC LIMIT 1");
    }

    [Fact]
    public async Task The_first_copy_has_every_row_and_the_next_passes_the_new_ones()
    {
        var copier = Copier();
        Assert.False(_status.IsUsable);
        await AssertSameAsync(copier);
        Assert.True(_status.IsUsable);
        Assert.Equal(0, LastDifferences());

        Snapshot("CC01", Now.AddMinutes(-1), 900);
        Lot(Now.AddMinutes(-1));
        _source.Execute("UPDATE Machines SET MachineName = 'Ligne 1' WHERE MachineId = 'CC01'");
        await AssertSameAsync(copier);
    }

    [Fact]
    public async Task Rows_written_late_changed_or_removed_are_found_by_the_comparison()
    {
        await AssertSameAsync(Copier());
        var late = Snapshot("CC01", Now.AddDays(-1).AddMinutes(1), 25);
        _source.Execute("UPDATE produzione SET totale_confezioni = 5 WHERE progressivo = 45");
        _source.Execute("DELETE FROM produzione WHERE progressivo = (SELECT MAX(progressivo) FROM produzione WHERE numero_linea = 'PC01' AND tempo_fine < @t)", new { t = SnapshotDb.Text(Now.AddHours(-12)) });
        await AssertSameAsync(Copier());
        Assert.True(LastDifferences() >= 2);
        // The same row, moved to another time.
        _source.Execute("UPDATE produzione SET tempo_fine = @t WHERE progressivo = @late", new { late, t = SnapshotDb.Text(Now.AddMinutes(-3)) });
        await AssertSameAsync(Copier());
    }

    // The collectors update their lots in place: the open one at every poll
    // (its end moves), and the start of one already closed (RIC2). A
    // weigher's clock may run ahead. Two snapshots of one line may also have
    // the same time: both are copied.
    [Fact]
    public async Task Lots_changed_in_place_and_rows_written_twice_are_copied_as_they_are()
    {
        Lot(Now.AddHours(-20));
        var closed = _id;
        Lot(Now.AddHours(-9));
        var open = _id;
        var copier = Copier();
        await AssertSameAsync(copier);
        _source.Execute("UPDATE lotto SET ora_fine = @t, dimensione = 1200 WHERE ID_lotto = @open", new { open, t = SnapshotDb.Text(Now.AddSeconds(47)) });
        Snapshot("CC01", Now.AddMinutes(-1), 900);
        Snapshot("CC01", Now.AddMinutes(-1), 900);
        await AssertSameAsync(copier);
        _source.Execute("UPDATE lotto SET ora_inizio = @t WHERE ID_lotto = @closed", new { closed, t = SnapshotDb.Text(Now.AddHours(-22)) });
        await AssertSameAsync(Copier());
    }

    // An old day is only seen by the comparison of the whole history, once a day.
    [Fact]
    public async Task An_old_day_is_corrected_by_the_daily_comparison()
    {
        await AssertSameAsync(Copier());
        _source.Execute("UPDATE produzione SET totale_confezioni = 7 WHERE progressivo = 1");
        await Copier().PassAsync();
        Assert.NotEqual(_source.Rows(All), _copy.Rows(All));
        _copy.Execute("UPDATE CopyInfo SET FullCompareAt = @old", new { old = Now.AddDays(-2) });
        await AssertSameAsync(Copier());
        Assert.Equal(1, LastDifferences());
    }

    [Fact]
    public async Task Old_days_purged_at_the_source_are_kept()
    {
        await AssertSameAsync(Copier());
        var before = _copy.Rows(All);
        _source.Execute("DELETE FROM produzione WHERE tempo_fine < @t", new { t = SnapshotDb.Text(Now.AddDays(-8)) });
        _copy.Execute("UPDATE CopyInfo SET FullCompareAt = NULL");
        await Copier().PassAsync();
        Assert.Null(_status.Error);
        Assert.Equal(before, _copy.Rows(All));
        Assert.Equal(0, LastDifferences());
    }

    [Fact]
    public async Task A_line_added_later_comes_with_its_history_and_a_date_in_the_future_blocks_nothing()
    {
        for (var i = 0; i < 5; i++)
            Snapshot("PL01", Now.AddDays(-20).AddMinutes(i), i);
        var copier = Copier();
        await AssertSameAsync(copier);
        _copy.Execute("DELETE FROM produzione WHERE numero_linea = 'PL01'");
        _source.Execute("INSERT INTO Machines VALUES ('PL01', 'Ligne PL01', 'PL', 'Pate longue', '', 1)");
        Snapshot("CC01", Now.AddDays(300), 1000);
        await AssertSameAsync(copier);
        Snapshot("CC01", Now.AddMinutes(-1), 1001);
        await AssertSameAsync(copier);
    }

    [Fact]
    public async Task A_first_copy_that_fails_is_begun_again_and_never_read()
    {
        _source.Execute("DELETE FROM Machines");
        Assert.False(await Copier().PassAsync());
        Assert.False(_status.IsUsable);
        _source.Execute("INSERT INTO Machines VALUES ('CC01', '', '', '', '', 1), ('PC01', '', '', '', '', 1)");
        await AssertSameAsync(Copier());
        Assert.True(_status.IsUsable);
    }

    [Fact]
    public async Task The_screens_read_the_copy_only_while_it_can_be_trusted()
    {
        var screens = new StatsLiveConnectionFactory(_source, _copy, _status, readCopy: true);
        Assert.False(screens.ReadsCopy);
        var copier = Copier();
        await copier.PassAsync();
        Assert.True(screens.ReadsCopy);
        Assert.False(new StatsLiveConnectionFactory(_source, _copy, _status, readCopy: false).ReadsCopy);

        // Behind: the original.
        _watch.Ahead = TimeSpan.FromMinutes(3);
        Assert.False(screens.ReadsCopy);
        await copier.PassAsync();
        Assert.True(screens.ReadsCopy);

        // The Stiavelli PC does not answer: the copy, however old, even after a restart of the site.
        _source.Down = true;
        await copier.PassAsync();
        _watch.Ahead = TimeSpan.FromMinutes(6);
        await copier.PassAsync();
        Assert.True(_status.SourceDown);
        Assert.True(screens.ReadsCopy);
        var restarted = new StatsLiveStatus(_watch);
        await new StatsLiveCopy(_source, _copy, restarted, _watch).PassAsync();
        Assert.True(restarted.IsUsable);

        // The copier has stopped: nothing it said counts any more.
        _watch.Ahead = TimeSpan.FromMinutes(12);
        Assert.False(screens.ReadsCopy);
    }

    [Fact]
    public void Clocks_that_disagree_or_a_copy_out_of_order_send_the_screens_to_the_original()
    {
        _status.Copied(TimeSpan.FromSeconds(-20));
        Assert.True(_status.IsUsable);
        _status.Copied(TimeSpan.FromSeconds(-40));
        Assert.False(_status.IsUsable);
        _status.Copied(TimeSpan.Zero);
        // The source answers, the copy fails: used until it is late.
        _status.Failed(ready: true, sourceDown: false, "disque plein");
        Assert.True(_status.IsUsable);
        _watch.Ahead = TimeSpan.FromMinutes(3);
        _status.Failed(ready: true, sourceDown: false, "disque plein");
        Assert.False(_status.IsUsable);
    }

    [Fact]
    public async Task The_figures_are_the_same_from_the_copy_and_the_original_is_left_alone()
    {
        await AssertSameAsync(Copier());
        var settings = new AppSettings { DataStartDate = Now.Date.AddDays(-45), PlannedBreaks = new() };
        async Task<string> FiguresAsync(IDbConnectionFactory factory)
        {
            // An application database each: the finished days it stores would answer for the second.
            using var app = new TestApp();
            await PlantDataLocation.WriteAsync(app.AppData, PlantDataMode.Application, "test");
            ProductionRepository.ClearDayCache();
            var repository = new ProductionRepository(factory, app.AppData, settings);
            return JsonSerializer.Serialize((await repository.GetMachinesAsync(),
                (await repository.GetLotsForMachinesAsync(new[] { "CC01", "PC01" }, Now.Date.AddDays(-13), Now.Date.AddDays(-1))).OrderBy(b => b.MachineId).ThenBy(b => b.StartTime),
                (await repository.GetLatestStatusAsync("CC01"))!.CurrentProduction), new JsonSerializerOptions { IncludeFields = true });
        }
        var original = await FiguresAsync(_source);
        Assert.Contains("CC01", original);
        var screens = new StatsLiveConnectionFactory(_source, _copy, _status, readCopy: true);
        var opened = _source.Opened;
        Assert.Equal(original, await FiguresAsync(screens));
        // Opened once per repository, without a query, for the name of the database.
        Assert.InRange(_source.Opened - opened, 0, 1);
    }

    // PCs still on 2.0: the note is written and read in stats itself.
    [Fact]
    public async Task What_is_written_in_stats_never_goes_to_the_copy()
    {
        await AssertSameAsync(Copier());
        const string notes = "CREATE TABLE Notes (NoteId INTEGER PRIMARY KEY, Content TEXT, CreatedByEmployeeId INTEGER, CreatedAt TEXT, IsActive INTEGER); CREATE TABLE Employees (EmployeeId INTEGER);";
        _source.Execute(notes);
        _copy.Execute(notes);
        using var app = new TestApp();
        await PlantDataLocation.WriteAsync(app.AppData, PlantDataMode.Legacy, "test");
        var repository = new ProductionRepository(new StatsLiveConnectionFactory(_source, _copy, _status, readCopy: true), app.AppData, new AppSettings());
        await repository.SetActiveNoteAsync("Nettoyage", ChangeAuthor.Kiosk);
        await repository.UpdateMachineNameAsync("CC01", "Ligne 1", ChangeAuthor.Kiosk);
        Assert.Equal("Nettoyage", (await repository.GetActiveNoteAsync())!.Content);
        Assert.Contains("Ligne 1", _source.Rows(AllMachines));
        Assert.DoesNotContain("Ligne 1", _copy.Rows(AllMachines));
        Assert.Equal("[]", _copy.Rows("SELECT * FROM Notes"));
    }
}
