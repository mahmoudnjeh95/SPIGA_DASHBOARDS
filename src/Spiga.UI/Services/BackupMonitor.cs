using System.Data;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// What the backup alert checks (section Spiga:BackupMonitor of the site's
// settings). Empty by default: nothing is checked, as on the plant PCs.
public sealed class BackupMonitorOptions
{
    // Databases backed up on the application database's SQL Server
    // (tools\db-backup on the web server): spiga_suivi, stats_copy.
    public List<string> LocalDatabases { get; set; } = [];

    // The database backed up on the production SQL Server itself (stats, on
    // the Stiavelli PC), read in its msdb history through the site's login.
    public string? RemoteDatabase { get; set; }

    // Where the production PC copies its backups on the web server
    // (C:\SpigaStatsBackups\stats). The site's account only needs to list it.
    public string? CopyFolder { get; set; }
    public string CopyPattern { get; set; } = "stats_*.bak";

    // A backup runs every 6 h: older than this is late.
    public double MaxAgeHours { get; set; } = 7;

    public bool Any => LocalDatabases.Count > 0 || !string.IsNullOrWhiteSpace(RemoteDatabase) || !string.IsNullOrWhiteSpace(CopyFolder);
}

// One thing checked: its last backup's age, or why it could not be read.
public sealed record BackupObservation(string Label, TimeSpan? Age, DateTime? LastAt, string? Error = null);

public sealed record BackupAlert(string Label, string Message);

// The administrators' backup alert: late or missing backups, read from SQL
// Server's own history and from the folder the production PC copies into.
// Read at most every few minutes, whoever asks.
public sealed class BackupMonitor(BackupMonitorOptions options, AppDbOptions appDb, IDbConnectionFactory production, TimeProvider clock)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<BackupAlert> _alerts = [];
    private DateTimeOffset _readAt = DateTimeOffset.MinValue;

    public bool IsActive => options.Any;

    public async Task<IReadOnlyList<BackupAlert>> GetAlertsAsync()
    {
        if (!IsActive)
            return [];
        if (clock.GetUtcNow() - _readAt < CacheFor)
            return _alerts;
        await _gate.WaitAsync();
        try
        {
            if (clock.GetUtcNow() - _readAt >= CacheFor)
            {
                _alerts = Evaluate(await ObserveAsync(), TimeSpan.FromHours(options.MaxAgeHours));
                _readAt = clock.GetUtcNow();
            }
            return _alerts;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static IReadOnlyList<BackupAlert> Evaluate(IEnumerable<BackupObservation> observations, TimeSpan maxAge)
    {
        var alerts = new List<BackupAlert>();
        foreach (var o in observations)
        {
            if (o.Error != null)
                alerts.Add(new(o.Label, "impossible de vérifier : " + o.Error));
            else if (o.Age is not { } age)
                alerts.Add(new(o.Label, "aucune sauvegarde trouvée."));
            else if (age > maxAge)
                alerts.Add(new(o.Label, $"dernière sauvegarde il y a {Ago(age)}{(o.LastAt is { } at ? $" ({at:dd/MM HH:mm})" : "")}."));
        }
        return alerts;
    }

    public static string Ago(TimeSpan age)
        => age.TotalHours >= 48 ? $"{(int)age.TotalDays} jours" : age.TotalHours >= 1 ? $"{(int)age.TotalHours} h" : $"{Math.Max(1, (int)age.TotalMinutes)} min";

    private async Task<List<BackupObservation>> ObserveAsync()
    {
        var found = new List<BackupObservation>();
        if (options.LocalDatabases.Count > 0 && appDb.Provider == AppDbProvider.SqlServer)
            found.AddRange(await ReadHistoryAsync(AppData.ConnectionFor(appDb), options.LocalDatabases, db => db));
        if (!string.IsNullOrWhiteSpace(options.RemoteDatabase) && production.Provider == DatabaseProvider.SqlServer)
            found.AddRange(await ReadHistoryAsync(StatsLiveConnectionFactory.OriginalOf(production), [options.RemoteDatabase], db => db + " (PC Stiavelli)"));
        if (!string.IsNullOrWhiteSpace(options.CopyFolder))
            found.Add(ReadCopyFolder(options.CopyFolder, options.CopyPattern));
        return found;
    }

    // Last full backup per database in msdb, its age computed by that
    // server's own clock.
    private static async Task<IEnumerable<BackupObservation>> ReadHistoryAsync(IDbConnectionFactory factory, IReadOnlyList<string> databases, Func<string, string> label)
    {
        try
        {
            return await Task.Run(() =>
            {
                using var cn = factory.CreateConnection();
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 15;
                var names = new List<string>();
                for (var i = 0; i < databases.Count; i++)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = "@db" + i;
                    p.Value = databases[i];
                    cmd.Parameters.Add(p);
                    names.Add(p.ParameterName);
                }
                cmd.CommandText =
                    "SELECT database_name, DATEDIFF(SECOND, MAX(backup_finish_date), GETDATE()), MAX(backup_finish_date) " +
                    $"FROM msdb.dbo.backupset WHERE type = 'D' AND database_name IN ({string.Join(", ", names)}) GROUP BY database_name";
                var last = new Dictionary<string, (TimeSpan Age, DateTime At)>(StringComparer.OrdinalIgnoreCase);
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        last[r.GetString(0)] = (TimeSpan.FromSeconds(Convert.ToInt64(r.GetValue(1))), r.GetDateTime(2));
                return databases.Select(db => last.TryGetValue(db, out var b)
                    ? new BackupObservation(label(db), b.Age, b.At)
                    : new BackupObservation(label(db), null, null)).ToList();
            });
        }
        catch (Exception ex)
        {
            AppLogger.Log("Alerte sauvegardes : historique illisible : " + ex.Message);
            return databases.Select(db => new BackupObservation(label(db), null, null, "historique des sauvegardes illisible.")).ToList();
        }
    }

    private BackupObservation ReadCopyFolder(string folder, string pattern)
    {
        const string label = "Copie de stats sur le serveur web";
        try
        {
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists)
                return new(label, null, null, $"dossier {folder} introuvable ou non accessible.");
            var newest = dir.EnumerateFiles(pattern).MaxBy(f => f.LastWriteTimeUtc);
            return newest == null
                ? new(label, null, null)
                : new(label, clock.GetUtcNow().UtcDateTime - newest.LastWriteTimeUtc, newest.LastWriteTime);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Alerte sauvegardes : dossier des copies illisible : " + ex.Message);
            return new(label, null, null, $"dossier {folder} non lisible.");
        }
    }
}
