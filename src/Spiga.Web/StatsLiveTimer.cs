using SpigaDashboards.App.Data;
using SpigaDashboards.App.Services;
using Spiga.UI.Services;

namespace Spiga.Web;

// Section Spiga:StatsLive (tools\stats-live). Empty: no copy, the screens
// read the Stiavelli PC.
internal sealed class StatsLiveOptions
{
    public string? SqlServer { get; set; }
    public bool Read { get; set; }
    public int EverySeconds { get; set; } = 30;
}

// Keeps the local copy of stats up to date as long as the site runs.
internal sealed class StatsLiveTimer(StatsLiveCopy copy, StatsLiveStatus status, StatsLiveOptions options, SiteStart start) : BackgroundService
{
    // A first copy that failed reads everything again: not every 30 s.
    private static readonly TimeSpan AfterFailedLoad = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // The site starts first.
        await Task.Yield();
        string? logged = null;
        try
        {
            await start.WhenReadyAsync(stop);
            while (true)
            {
                var loaded = true;
                try
                {
                    loaded = await copy.PassAsync(stop);
                    // The same failure is logged once, and its end.
                    if (status.Error != logged)
                        AppLogger.Log(status.Error is { } error
                            ? "Copie locale de stats : " + (status.SourceDown ? "PC Stiavelli injoignable : " : "") + error
                            : "Copie locale de stats : de nouveau à jour.");
                    logged = status.Error;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An error here would stop the whole site; the screens
                    // read the Stiavelli PC once the copy is late.
                }
                await Task.Delay(loaded ? TimeSpan.FromSeconds(Math.Max(10, options.EverySeconds)) : AfterFailedLoad, stop);
            }
        }
        catch (OperationCanceledException)
        {
            // The site stops.
        }
    }
}
