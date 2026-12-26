using Spiga.Data;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using Xunit;

namespace Spiga.Tests;

// The administrators' backup alert: what counts as late, missing or unreadable.
public class BackupMonitorTests
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(7);

    [Fact]
    public void A_recent_backup_raises_nothing()
        => Assert.Empty(BackupMonitor.Evaluate([new("spiga_suivi", TimeSpan.FromHours(5.9), new DateTime(2026, 12, 7, 0, 0, 0))], MaxAge));

    [Fact]
    public void A_late_missing_or_unreadable_backup_raises_one_alert_each()
    {
        var alerts = BackupMonitor.Evaluate(
        [
            new("spiga_suivi", TimeSpan.FromHours(9.5), new DateTime(2026, 12, 7, 0, 0, 0)),
            new("stats_copy", null, null),
            new("stats (PC Stiavelli)", null, null, "historique des sauvegardes illisible."),
            new("ok", TimeSpan.FromMinutes(30), DateTime.Now),
        ], MaxAge);

        Assert.Equal(3, alerts.Count);
        Assert.Equal("dernière sauvegarde il y a 9 h (07/12 00:00).", alerts[0].Message);
        Assert.Equal("aucune sauvegarde trouvée.", alerts[1].Message);
        Assert.Equal("impossible de vérifier : historique des sauvegardes illisible.", alerts[2].Message);
    }

    [Theory]
    [InlineData(0.2, "12 min")]
    [InlineData(0.001, "1 min")]
    [InlineData(9.5, "9 h")]
    [InlineData(47, "47 h")]
    [InlineData(800, "33 jours")]
    public void Ages_read_naturally(double hours, string expected)
        => Assert.Equal(expected, BackupMonitor.Ago(TimeSpan.FromHours(hours)));

    [Fact]
    public async Task Nothing_is_checked_without_settings()
    {
        var monitor = new BackupMonitor(new BackupMonitorOptions(), AppDbOptions.ForSqliteFile(Path.GetTempFileName()),
            new ConnectionStringFactory(DatabaseProvider.Sqlite, "Data Source=:memory:"), TimeProvider.System);
        Assert.False(monitor.IsActive);
        Assert.Empty(await monitor.GetAlertsAsync());
    }

    [Fact]
    public async Task The_copy_folder_alerts_when_its_newest_copy_is_late_or_the_folder_is_missing()
    {
        var folder = Directory.CreateTempSubdirectory("spiga-backup-test").FullName;
        try
        {
            var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            var old = Path.Combine(folder, "stats_20261207_000000.bak");
            var newer = Path.Combine(folder, "stats_20261207_030000.bak");
            File.WriteAllText(old, "x");
            File.WriteAllText(newer, "x");
            File.SetLastWriteTimeUtc(old, now.AddHours(-12));
            File.SetLastWriteTimeUtc(newer, now.AddHours(-9));

            var alerts = await Monitor(folder, now).GetAlertsAsync();
            var alert = Assert.Single(alerts);
            Assert.StartsWith("dernière sauvegarde il y a 9 h", alert.Message);

            File.SetLastWriteTimeUtc(newer, now.AddHours(-1));
            Assert.Empty(await Monitor(folder, now).GetAlertsAsync());

            Assert.StartsWith("impossible de vérifier", Assert.Single(await Monitor(Path.Combine(folder, "absent"), now).GetAlertsAsync()).Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static BackupMonitor Monitor(string folder, DateTime now)
        => new(new BackupMonitorOptions { CopyFolder = folder }, AppDbOptions.ForSqliteFile(Path.GetTempFileName()),
            new ConnectionStringFactory(DatabaseProvider.Sqlite, "Data Source=:memory:"), new FixedClock(now));
}
