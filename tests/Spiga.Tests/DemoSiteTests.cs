using System.IO.Compression;
using Dapper;
using Microsoft.Data.Sqlite;
using Spiga.UI.Services;

namespace Spiga.Tests;

// The demonstration site: never the plant's databases, a storage of its own,
// and data that move by themselves without a row of the future.
public sealed class DemoSiteTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 28, 22, 0, 0);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"spiga-demo-{Guid.NewGuid():N}");
    private readonly Clock _clock = new() { Now = T0 };

    public DemoSiteTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime Now { get; set; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    // ---------- options ----------

    [Fact]
    public void Demo_is_off_by_default_and_checks_nothing_then()
    {
        Assert.False(new DemoOptions().Enabled);
        new DemoOptions().Check([KeyValuePair.Create<string, string?>("Spiga:Production:SqlServer", "Server=x")]);
    }

    [Theory]
    [InlineData("Spiga:Production:SqlServer")]
    [InlineData("Spiga:AppDatabase:SqlServer")]
    [InlineData("Spiga:StatsLive:SqlServer")]
    public void Demo_refuses_to_start_with_a_sql_server(string key)
    {
        var options = new DemoOptions { Enabled = true, DataFolder = _root };
        var error = Assert.Throws<InvalidOperationException>(() => options.Check([KeyValuePair.Create<string, string?>(key, "Server=x;Password=secret")]));
        Assert.Contains(key, error.Message);
        Assert.DoesNotContain("secret", error.Message);
        options.Check([KeyValuePair.Create<string, string?>(key, "")]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("data")]
    public void Demo_needs_a_full_data_folder(string folder)
        => Assert.Throws<InvalidOperationException>(() => new DemoOptions { Enabled = true, DataFolder = folder }.Check([]));

    [Fact]
    public void Demo_keeps_its_browser_storage_apart()
    {
        Assert.Equal("spiga.session", new DemoMode(false).StorageKey("spiga.session"));
        Assert.Equal("demo.spiga.session", new DemoMode(true).StorageKey("spiga.session"));
    }

    // Whatever the moment, the operator offered is at work.
    [Theory]
    [InlineData("Equipe B", "Brigade 3", "b", "3")]
    [InlineData("Equipe D", "Brigade 1", "d", "1")]
    [InlineData("", "", "a", "1")]
    public void Accounts_are_of_the_teams_on_duty(string team, string brigade, string letter, string number)
        => Assert.Equal(["direction", "prod", "maint", "qualite", "resp.fab", "fab." + number, "ligne." + number, "resp.cond", "chef." + letter, "oper." + letter],
            DemoMode.Accounts(team, brigade).Select(a => a.Login));

    // ---------- the data that move ----------

    private const string Insert = "INSERT INTO Entries (Text, Version) VALUES (@text, 1)";
    private const string Validate = "UPDATE Entries SET Version = 2 WHERE Version = 1 AND Id = (SELECT Id FROM DemoKeys WHERE Key = @k)";

    private static string At(int minutes) => T0.AddMinutes(minutes).ToString("yyyy-MM-dd HH:mm:ss");

    private string Package(string stamp)
    {
        var folder = Path.Combine(_root, "src-" + stamp);
        Directory.CreateDirectory(folder);
        const string production = "CREATE TABLE produzione (progressivo INTEGER PRIMARY KEY AUTOINCREMENT, numero_linea TEXT, tempo_fine TEXT);" +
                                  "CREATE TABLE lotto (id_prod TEXT, ora_fine TEXT);";
        Make("spiga_dashboards.db", production + $"INSERT INTO produzione (numero_linea, tempo_fine) VALUES ('PL01', '{At(0)}')");
        Make("spiga_suivi.db", "CREATE TABLE Entries (Id INTEGER PRIMARY KEY AUTOINCREMENT, Text TEXT NOT NULL UNIQUE, Version INTEGER)");
        Make("demo-timeline.db", production +
            "CREATE TABLE DemoSql (Id INTEGER PRIMARY KEY, Sql TEXT); CREATE TABLE DemoSpan (StartAt TEXT, EndAt TEXT);" +
            "CREATE TABLE DemoStep (Id INTEGER PRIMARY KEY, At TEXT, Key TEXT, SqlId INTEGER, Args TEXT);" +
            string.Concat(Enumerable.Range(1, 60).Select(m => $"INSERT INTO produzione (numero_linea, tempo_fine) VALUES ('PL01', '{At(m)}');")) +
            $"INSERT INTO lotto VALUES ('a', '{At(5)}'), ('b', '{At(50)}');" +
            $"INSERT INTO DemoSpan VALUES ('{At(0)}', '{At(60)}');" +
            $"INSERT INTO DemoSql VALUES (1, '{Insert}'), (2, '{Validate}');" +
            $"INSERT INTO DemoStep VALUES (1, '{At(2)}', 'one', 1, '{{\"text\":\"un\"}}'), (2, '{At(3)}', 'two', 1, '{{\"text\":\"deux\"}}')," +
            $" (3, '{At(20)}', NULL, 2, '{{\"k\":\"one\"}}'), (4, '{At(20)}', NULL, 2, '{{\"k\":\"two\"}}'), (5, '{At(40)}', 'three', 1, '{{\"text\":\"trois\"}}')");
        File.WriteAllText(Path.Combine(folder, "stamp.txt"), stamp);
        var zip = Path.Combine(_root, stamp + ".zip");
        ZipFile.CreateFromDirectory(folder, zip);
        return zip;

        void Make(string name, string sql)
        {
            using var c = new SqliteConnection($"Data Source={Path.Combine(folder, name)};Pooling=False");
            c.Execute(sql);
        }
    }

    private DemoPlayer Player(string package) => new(package, Path.Combine(_root, "data"), _clock);

    private static T Read<T>(string file, string sql)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        return c.ExecuteScalar<T>(sql)!;
    }

    private static void Write(string file, string sql)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Execute(sql);
    }

    [Fact]
    public async Task Rows_come_when_their_time_does_once_and_never_before()
    {
        var player = Player(Package("p1"));
        player.Install();
        Assert.Equal((0, 0), await player.AdvanceAsync());

        _clock.Now = T0.AddMinutes(5);
        Assert.Equal((5, 2), await player.AdvanceAsync());
        Assert.Equal((0, 0), await player.AdvanceAsync());
        Assert.Equal(At(5), Read<string>(player.Production, "SELECT MAX(tempo_fine) FROM produzione"));
        Assert.Equal(1, Read<int>(player.Production, "SELECT COUNT(*) FROM lotto"));

        // The site was down for half an hour: all of it at once, in order.
        _clock.Now = T0.AddMinutes(35);
        Assert.Equal((30, 2), await Player(Path.Combine(_root, "p1.zip")).AdvanceAsync());
        Assert.Equal(36, Read<int>(player.Production, "SELECT COUNT(*) FROM produzione"));
        Assert.Equal(2, Read<int>(player.Application, "SELECT COUNT(*) FROM Entries WHERE Version = 2"));
    }

    // A page is reading (a long statistic) while the rows are written, and
    // others come and go: none of them waits nor fails.
    [Fact]
    public async Task Readers_never_fail_while_the_rows_are_played()
    {
        var player = Player(Package("p1"));
        player.Install();
        foreach (var file in new[] { player.Production, player.Application })
            Assert.Equal("wal", Read<string>(file, "PRAGMA journal_mode"));

        using var slow = new SqliteConnection($"Data Source={player.Production};Pooling=False;Default Timeout=1");
        slow.Open();
        using var rows = slow.ExecuteReader("SELECT * FROM produzione");
        Assert.True(rows.Read());

        using var stop = new CancellationTokenSource();
        // Threads of their own, all reading before the first row is written:
        // the other tests may keep the pool busy.
        using var reading = new CountdownEvent(3);
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
        {
            var reads = 0;
            for (; !stop.IsCancellationRequested; reads++)
            {
                using var c = new SqliteConnection($"Data Source={player.Production};Pooling=False;Default Timeout=1");
                c.ExecuteScalar<int>("SELECT COUNT(*) FROM produzione");
                if (reads == 0)
                    reading.Signal();
            }
            return reads;
        }, TaskCreationOptions.LongRunning)).ToList();
        Assert.True(reading.Wait(TimeSpan.FromSeconds(60)));
        for (var minute = 1; minute <= 60; minute++)
        {
            _clock.Now = T0.AddMinutes(minute);
            Assert.Equal(1, (await player.AdvanceAsync()).Snapshots);
        }
        stop.Cancel();
        Assert.All(await Task.WhenAll(readers), reads => Assert.True(reads > 0));
    }

    [Fact]
    public async Task What_was_typed_on_the_screens_stays()
    {
        var player = Player(Package("p1"));
        player.Install();
        _clock.Now = T0.AddMinutes(5);
        await player.AdvanceAsync();
        Write(player.Application, "UPDATE Entries SET Version = 5 WHERE Text = 'un'; INSERT INTO Entries (Text, Version) VALUES ('trois', 1)");

        // The third insertion meets the one typed: left out, nothing else is.
        _clock.Now = T0.AddMinutes(60);
        Assert.Equal((55, 3), await player.AdvanceAsync());
        Assert.Equal("un:5,deux:2,trois:1", Read<string>(player.Application, "SELECT group_concat(Text || ':' || Version) FROM (SELECT * FROM Entries ORDER BY Id)"));
    }

    [Fact]
    public async Task A_restart_keeps_the_data_and_a_new_package_replaces_them()
    {
        var first = Package("p1");
        var player = Player(first);
        player.Install();
        _clock.Now = T0.AddMinutes(10);
        await player.AdvanceAsync();
        Player(first).Install();
        Assert.Equal(11, Read<int>(player.Production, "SELECT COUNT(*) FROM produzione"));

        var next = Player(Package("p2"));
        next.Install();
        Assert.Equal(1, Read<int>(next.Production, "SELECT COUNT(*) FROM produzione"));
        Assert.Equal((10, 2), await next.AdvanceAsync());
    }

    // The real packager, on a short period: everything it announces for the
    // next hours is played, and nothing is refused by the real tables.
    [PythonFact]
    public async Task The_real_package_plays_through()
    {
        var zip = Path.Combine(_root, "demo-data.zip");
        var (code, output) = SeedData.Run("demo_package.py", "--out", zip, "--now", "2026-12-28 22:00", "--days", "20", "--ahead", "1");
        Assert.True(code == 0, output);
        var player = Player(zip);
        player.Install();
        var timeline = Path.Combine(_root, "data", "demo-timeline.db");

        _clock.Now = T0.AddHours(20);
        var now = _clock.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var due = (Read<int>(timeline, $"SELECT COUNT(*) FROM produzione WHERE tempo_fine <= '{now}'"),
                   Read<int>(timeline, $"SELECT COUNT(*) FROM DemoStep WHERE At <= '{now}'"));
        Assert.True(due.Item1 > 8000 && due.Item2 > 100, due.ToString());
        Assert.Equal(due, await player.AdvanceAsync());

        Assert.True(string.CompareOrdinal(Read<string>(player.Production, "SELECT MAX(tempo_fine) FROM produzione"), now) <= 0);
        Assert.True(string.CompareOrdinal(Read<string>(player.Application, "SELECT MAX(At) FROM AuditLog"), now) <= 0);
        // Each key inserted by a step is a row really there: none was refused.
        var keys = Read<int>(timeline, $"SELECT COUNT(*) FROM DemoStep WHERE Key IS NOT NULL AND At <= '{now}'");
        Assert.Equal(keys, Read<int>(player.Application, "SELECT COUNT(*) FROM DemoKeys"));
        // The night and the morning are over and pointed; the afternoon, in progress, is left to do.
        Assert.Equal("2026-12-28/3,2026-12-29/1", Read<string>(player.Application, "SELECT group_concat(Poste) FROM (SELECT substr(ProductionDate, 1, 10) || '/' || ShiftId Poste" +
            " FROM AttendanceSheets WHERE ProductionDate >= '2026-12-29' OR (ProductionDate LIKE '2026-12-28%' AND ShiftId = 3) ORDER BY 1)"));
        Assert.True(Read<int>(player.Application, "SELECT COUNT(*) FROM WasteEntries WHERE CreatedAt > '2026-12-29'") > 5);
        Assert.Equal(0, Read<int>(player.Application, "SELECT COUNT(*) FROM AttendanceSheets s WHERE NOT EXISTS (SELECT 1 FROM AttendanceLines l WHERE l.SheetId = s.Id)"));
    }
}
