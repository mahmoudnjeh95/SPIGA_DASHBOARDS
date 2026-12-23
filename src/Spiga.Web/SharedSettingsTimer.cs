using Spiga.UI.Services;

namespace Spiga.Web;

// Runs SharedSettingsWatch every 30 s as long as the site runs.
internal sealed class SharedSettingsTimer(SharedSettingsWatch watch) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Every);
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
                await watch.CheckAsync();
        }
        catch (OperationCanceledException)
        {
            // The site stops.
        }
    }
}
