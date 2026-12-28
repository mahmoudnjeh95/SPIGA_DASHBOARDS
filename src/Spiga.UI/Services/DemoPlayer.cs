using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// The data of the demonstration site: installs the package made by
// database/demo_package.py, then plays what it holds for later, each row when
// its time comes. SQLite files of its own folder only.
public sealed class DemoPlayer(string package, string folder, TimeProvider clock)
{
    private const string StampFile = "stamp.txt";
    private static readonly string[] Files = { "spiga_dashboards.db", "spiga_suivi.db", "demo-timeline.db" };

    private readonly SemaphoreSlim _one = new(1, 1);
    private bool _overLogged;

    public string Production => Path.Combine(folder, Files[0]);
    public string Application => Path.Combine(folder, Files[1]);
    private string Timeline => Path.Combine(folder, Files[2]);

    private string Now => clock.GetLocalNow().DateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // A package not installed yet replaces the databases, entries typed during
    // the demonstration included; the one in place is left as it is.
    public void Install()
    {
        Directory.CreateDirectory(folder);
        using var archive = ZipFile.OpenRead(package);
        using var reader = new StreamReader((archive.GetEntry(StampFile) ?? throw new InvalidDataException($"{package} : pas de {StampFile}.")).Open());
        var stamp = reader.ReadToEnd().Trim();
        var installed = Path.Combine(folder, StampFile);
        if (File.Exists(installed) && File.ReadAllText(installed).Trim() == stamp && Files.All(f => File.Exists(Path.Combine(folder, f))))
            return;

        // The stamp goes first and comes back last: an installation cut short
        // starts again.
        File.Delete(installed);
        foreach (var name in Files)
        {
            var path = Path.Combine(folder, name);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                File.Delete(path + suffix);
            (archive.GetEntry(name) ?? throw new InvalidDataException($"{package} : pas de {name}.")).ExtractToFile(path);
        }
        using (var production = Open(Production))
        {
            // Read by the screens while a row is written.
            Run(production, null, "PRAGMA journal_mode = WAL");
            Run(production, null, "CREATE TABLE DemoProgress (At TEXT NOT NULL)");
            Run(production, null, "INSERT INTO DemoProgress SELECT MAX(tempo_fine) FROM produzione");
        }
        using (var application = Open(Application))
        {
            Run(application, null, "PRAGMA journal_mode = WAL");
            Run(application, null, "CREATE TABLE DemoProgress (Step INTEGER NOT NULL)");
            Run(application, null, "INSERT INTO DemoProgress VALUES (0)");
            Run(application, null, "CREATE TABLE DemoKeys (Key TEXT NOT NULL PRIMARY KEY, Id INTEGER NOT NULL)");
        }
        File.WriteAllText(installed, stamp);
        AppLogger.Log($"Démonstration : données {stamp} installées dans {folder}.");
    }

    // Everything due since the last time, however long ago; never a row of
    // the future. Returns how many snapshots and statements were played.
    public async Task<(int Snapshots, int Steps)> AdvanceAsync()
    {
        await _one.WaitAsync();
        try
        {
            var now = Now;
            var played = (AdvanceProduction(now), AdvanceApplication(now));
            WarnWhenOver(now);
            return played;
        }
        finally
        {
            _one.Release();
        }
    }

    private int AdvanceProduction(string now)
    {
        using var c = Open(Production);
        Run(c, null, "ATTACH DATABASE @file AS later", ("@file", Timeline));
        var columns = new List<string>();
        using (var info = c.CreateCommand())
        {
            info.CommandText = "SELECT name FROM pragma_table_info('produzione') WHERE name <> 'progressivo'";
            using var r = info.ExecuteReader();
            while (r.Read())
                columns.Add(r.GetString(0));
        }
        var list = string.Join(", ", columns);
        // BEGIN IMMEDIATE: the mark is read and moved by one writer at a time.
        using var t = c.BeginTransaction();
        const string due = "> (SELECT At FROM main.DemoProgress)";
        var rows = Run(c, t, $"INSERT INTO main.produzione ({list}) SELECT {list} FROM later.produzione WHERE tempo_fine {due} AND tempo_fine <= @now ORDER BY tempo_fine, numero_linea",
            ("@now", now));
        Run(c, t, $"INSERT INTO main.lotto SELECT * FROM later.lotto WHERE ora_fine {due} AND ora_fine <= @now", ("@now", now));
        Run(c, t, "UPDATE main.DemoProgress SET At = @now WHERE At < @now", ("@now", now));
        t.Commit();
        return rows;
    }

    private sealed record Step(long Id, string? Key, string Sql, string Args);

    private int AdvanceApplication(string now)
    {
        using var c = Open(Application);
        Run(c, null, "ATTACH DATABASE @file AS later", ("@file", Timeline));
        using var t = c.BeginTransaction();
        var steps = new List<Step>();
        using (var read = Command(c, t,
                   "SELECT s.Id, s.Key, q.Sql, s.Args FROM later.DemoStep s JOIN later.DemoSql q ON q.Id = s.SqlId" +
                   " WHERE s.Id > (SELECT Step FROM main.DemoProgress) AND s.At <= @now ORDER BY s.Id", ("@now", now)))
        using (var r = read.ExecuteReader())
            while (r.Read())
                steps.Add(new Step(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3)));
        if (steps.Count == 0)
            return 0;
        foreach (var step in steps)
        {
            Run(c, t, "SAVEPOINT step");
            try
            {
                if (Run(c, t, step.Sql, Arguments(step.Args)) > 0 && step.Key != null)
                    Run(c, t, "INSERT OR REPLACE INTO main.DemoKeys (Key, Id) VALUES (@key, last_insert_rowid())", ("@key", step.Key));
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is not (5 or 6))    // busy, locked: all of it again later
            {
                // Something typed on the screens is in the way: this row is
                // left out, the others go on.
                Run(c, t, "ROLLBACK TO step");
                AppLogger.Log($"Démonstration : ligne {step.Id} non jouée : {ex.Message}");
            }
            Run(c, t, "RELEASE step");
        }
        Run(c, t, "UPDATE main.DemoProgress SET Step = @step", ("@step", steps[^1].Id));
        t.Commit();
        return steps.Count;
    }

    // The package holds some weeks: after that nothing moves any more.
    private void WarnWhenOver(string now)
    {
        if (_overLogged)
            return;
        using var c = Open(Timeline);
        using var read = Command(c, null, "SELECT EndAt FROM DemoSpan");
        if (read.ExecuteScalar() is string end && string.CompareOrdinal(end, now) < 0)
        {
            _overLogged = true;
            AppLogger.Log($"Démonstration : les données s'arrêtent au {end}. Déployez-la de nouveau pour la suite.");
        }
    }

    private static (string, object?)[] Arguments(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().Select(p => ("@" + p.Name, p.Value.ValueKind switch
        {
            JsonValueKind.Null => (object?)null,
            JsonValueKind.Number => p.Value.TryGetInt64(out var whole) ? whole : p.Value.GetDouble(),
            _ => p.Value.GetString(),
        })).ToArray();
    }

    // Not pooled: an attached file stays with its connection.
    private static SqliteConnection Open(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 20,
        }.ToString());
        c.Open();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? t, string sql, params (string Name, object? Value)[] args)
    {
        var command = c.CreateCommand();
        command.Transaction = t;
        command.CommandText = sql;
        foreach (var (name, value) in args)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Run(SqliteConnection c, SqliteTransaction? t, string sql, params (string Name, object? Value)[] args)
    {
        using var command = Command(c, t, sql, args);
        return command.ExecuteNonQuery();
    }
}
