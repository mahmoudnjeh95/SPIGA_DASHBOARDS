using SpigaDashboards.App.Services;
using Spiga.UI.Services;

namespace Spiga.Web;

// Demonstration site only: plays the rows that are due, every 30 s.
internal sealed class DemoTimer(DemoPlayer player, SiteStart start) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        string? logged = null;
        try
        {
            await start.WhenReadyAsync(stop);
            using var timer = new PeriodicTimer(Every);
            while (await timer.WaitForNextTickAsync(stop))
            {
                try
                {
                    await player.AdvanceAsync();
                    logged = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Tried again at the next tick, nothing is lost; the same
                    // failure is logged once.
                    if (logged != ex.Message)
                        AppLogger.Log("Démonstration : données non avancées : " + ex.Message);
                    logged = ex.Message;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The site stops.
        }
    }
}
