using SpigaDashboards.App.Services;

namespace Spiga.Tests;

// The log is a help, never a condition: the account of an IIS app pool may not
// be allowed to write it.
public sealed class AppLoggerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"spiga-log-{Guid.NewGuid():N}");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_line_is_added_and_the_folder_made()
    {
        var log = Path.Combine(_root, "logs", "connection.log");
        AppLogger.Append(log, "un");
        AppLogger.Append(log, "deux");
        Assert.Equal(["un", "deux"], File.ReadAllLines(log).Select(l => l.Split("] ")[1]));
    }

    // Windows refuses to write on a folder as it refuses a forbidden file.
    [Fact]
    public void A_log_that_cannot_be_written_stops_nothing()
    {
        Directory.CreateDirectory(_root);
        Assert.Throws<UnauthorizedAccessException>(() => new FileStream(_root, FileMode.Append));
        AppLogger.Append(_root, "perdu");
    }
}
