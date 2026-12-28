using System.Data.Common;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// What the web site does with its database before it serves a page. After a
// restart of the server, IIS starts the site before SQL Server is ready
// (2 min 26 s before, on 28/12/2026): the site used to stop there, and IIS
// does not start it again by itself. Now it starts anyway, answers "starting"
// and tries again until the database is there.
public sealed class SiteStart(Func<Task> prepare, TimeSpan retryEvery)
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsReady => _ready.Task.IsCompletedSuccessfully;

    public Task WhenReadyAsync(CancellationToken stop) => _ready.Task.WaitAsync(stop);

    // Returns once ready, or as soon as the database does not answer, or after
    // patience: the site then starts, and the tries go on until stop. Any other
    // error of the first try (tables to update...) is thrown: a new version
    // that cannot work must not go live.
    public async Task BeginAsync(TimeSpan patience, CancellationToken stop)
    {
        var first = Task.Run(prepare, stop);
        if (await Task.WhenAny(first, Task.Delay(patience, stop)) == first)
        {
            try
            {
                await first;
                _ready.TrySetResult();
                return;
            }
            catch (DbException)
            {
                // Tried again below.
            }
        }
        _ = Task.Run(() => GoOnAsync(first, stop), CancellationToken.None);
    }

    private async Task GoOnAsync(Task attempt, CancellationToken stop)
    {
        string? logged = null;
        try
        {
            while (true)
            {
                try
                {
                    await attempt;
                    _ready.TrySetResult();
                    AppLogger.Log("Démarrage du site : base de l'application disponible, le site est ouvert.");
                    return;
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    // The same failure is logged once.
                    if (logged != ex.Message)
                        AppLogger.Log("Démarrage du site : base de l'application indisponible, nouvel essai en continu : " + ex.Message);
                    logged = ex.Message;
                }
                await Task.Delay(retryEvery, stop);
                attempt = Task.Run(prepare, stop);
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            // The site stops.
        }
    }

    // Shown meanwhile. It asks again by itself.
    public const string Page = """
        <!DOCTYPE html>
        <html lang="fr">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta http-equiv="refresh" content="5">
        <title>SPIGA - Démarrage</title>
        </head>
        <body style="margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;font-family:'Segoe UI',sans-serif;background:#f4f5f7;color:#1f2933">
        <main style="text-align:center;padding:24px">
        <h1 style="font-size:28px;margin:0 0 12px">Le site démarre</h1>
        <p style="font-size:18px;margin:0">La base de données n'est pas encore prête. Cette page s'ouvrira toute seule.</p>
        </main>
        </body>
        </html>
        """;
}
