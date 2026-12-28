using Microsoft.AspNetCore.DataProtection;
using Spiga.Data;
using Spiga.UI;
using Spiga.UI.Services;
using Spiga.Web.Components;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// No "Server: Kestrel" banner (under IIS, see deploy/web.config for IIS's own).
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

// Demonstration site (/demo beside the real one): simulated data, never the
// plant's databases. Its settings file is its own too.
var demo = builder.Configuration.GetSection("Spiga:Demo").Get<DemoOptions>() ?? new DemoOptions();
demo.Check(new[] { "Spiga:Production:SqlServer", "Spiga:AppDatabase:SqlServer", "Spiga:AppDatabase:AdminSqlServer", "Spiga:StatsLive:SqlServer" }
    .Select(k => KeyValuePair.Create(k, builder.Configuration[k])));
DemoPlayer? player = null;
if (demo.Enabled)
{
    Environment.SetEnvironmentVariable("SPIGA_SETTINGS_DIR", Path.Combine(demo.DataFolder, "settings"));
    player = new DemoPlayer(Path.Combine(AppContext.BaseDirectory, demo.Package), demo.DataFolder, TimeProvider.System);
    builder.Services.AddSingleton(player);
    builder.Services.AddHostedService<Spiga.Web.DemoTimer>();
    builder.Services.AddAntiforgery(o => o.Cookie.Name = ".Spiga.Demo.Antiforgery");
}
builder.Services.AddSingleton(new DemoMode(demo.Enabled));

// The sign-in kept in each browser tab (and a remembered TV) is encrypted
// with ASP.NET Data Protection keys. They are kept in a fixed folder outside
// the site, so a deployment or an app pool recycle does not make every open
// kiosk, TV and user session unreadable (back to the sign-in screen).
// Never inside the site folder: the deployment mirrors that folder.
var keysFolder = builder.Configuration["Spiga:DataProtection:KeysFolder"];
if (demo.Enabled)
    keysFolder = Path.Combine(demo.DataFolder, "keys");
else if (string.IsNullOrWhiteSpace(keysFolder))
    keysFolder = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SPIGA", "keys")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SPIGA", "keys");
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName(demo.Enabled ? "SPIGA Suivi Production - Demonstration" : "SPIGA Suivi Production")
    .PersistKeysToFileSystem(Directory.CreateDirectory(keysFolder));
if (OperatingSystem.IsWindows())
    dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);

// Production database (Stiavelli "stats", read only). Development: the
// SQLite copy in database\spiga_dashboards.db. Production: section
// Spiga:Production of appsettings.json (SQL Server connection string).
var productionSettings = new SettingsService().Load();
IDbConnectionFactory production;
var productionConnection = builder.Configuration["Spiga:Production:SqlServer"];
if (!string.IsNullOrWhiteSpace(productionConnection))
{
    productionSettings.Provider = DatabaseProvider.SqlServer;
    production = new ConnectionStringFactory(DatabaseProvider.SqlServer, productionConnection);
}
else
{
    // Development: database\spiga_dashboards.db, or another copy (a demo
    // replayed to the present day) given in Spiga:Production:SqliteFile.
    var sqliteFile = player?.Production ?? builder.Configuration["Spiga:Production:SqliteFile"];
    production = new SqliteConnectionFactory(string.IsNullOrWhiteSpace(sqliteFile) ? DatabasePathResolver.ResolveSqlitePath() : sqliteFile);
}

// Application database: SQL Server spiga_suivi on site, a SQLite file
// beside the dev database otherwise.
var appConnection = builder.Configuration["Spiga:AppDatabase:SqlServer"];
var appDb = !string.IsNullOrWhiteSpace(appConnection)
    ? new AppDbOptions { Provider = AppDbProvider.SqlServer, ConnectionString = appConnection }
    : AppDbOptions.ForSqliteFile(player?.Application ?? builder.Configuration["Spiga:AppDatabase:SqliteFile"]
        ?? Path.Combine(Path.GetDirectoryName(DatabasePathResolver.ResolveSqlitePath())!, "spiga_suivi.db"));

// Administrators' backup alert: what tools\db-backup backs up on this server
// and on the Stiavelli PC. Checked only against SQL Server (on site).
var backupMonitor = builder.Configuration.GetSection("Spiga:BackupMonitor").Get<BackupMonitorOptions>() ?? new BackupMonitorOptions();
if (appDb.Provider != AppDbProvider.SqlServer)
    backupMonitor = new BackupMonitorOptions();
builder.Services.AddSingleton(backupMonitor);

builder.Services.AddScoped<ISessionStore, Spiga.Web.BrowserSessionStore>();

// Local copy of the production database (tools\stats-live), off by default:
// kept up to date once its connection string is given, read by the screens
// once Read is true too.
var statsLive = builder.Configuration.GetSection("Spiga:StatsLive").Get<Spiga.Web.StatsLiveOptions>() ?? new Spiga.Web.StatsLiveOptions();
var screens = production;
if (!string.IsNullOrWhiteSpace(statsLive.SqlServer) && production.Provider == DatabaseProvider.SqlServer)
{
    var copy = new ConnectionStringFactory(DatabaseProvider.SqlServer, statsLive.SqlServer);
    var status = new StatsLiveStatus(TimeProvider.System);
    screens = new StatsLiveConnectionFactory(production, copy, status, statsLive.Read);
    builder.Services.AddSingleton(statsLive);
    builder.Services.AddSingleton(status);
    builder.Services.AddSingleton(new StatsLiveCopy(production, copy, status, TimeProvider.System));
    builder.Services.AddHostedService<Spiga.Web.StatsLiveTimer>();
}
builder.Services.AddSpigaSuivi(appDb, screens, productionSettings);
builder.Services.AddSingleton<IDesktopBridge, NoDesktop>();
// Settings saved by the desktop PCs reach the open screens by themselves.
builder.Services.AddHostedService<Spiga.Web.SharedSettingsTimer>();

SiteStart? start = null;
builder.Services.AddSingleton(_ => start!);

var app = builder.Build();

// IT: "dotnet Spiga.Web.dll --update-database [--switch-plant-data]" applies a version's table
// changes with the administrator connection Spiga:AppDatabase:AdminSqlServer
// (not kept in the running site's settings), then stops. The site's own
// login then only needs to read and write.
if (args.Contains("--update-database", StringComparer.OrdinalIgnoreCase))
{
    var admin = builder.Configuration["Spiga:AppDatabase:AdminSqlServer"];
    var updateOptions = string.IsNullOrWhiteSpace(admin) ? appDb : new AppDbOptions { Provider = AppDbProvider.SqlServer, ConnectionString = admin };
    var updater = new Migrator(new AppDb(updateOptions));
    var ran = await updater.MigrateAsync();
    if (updater.Warning != null)
        Console.WriteLine("ATTENTION : " + updater.Warning);
    await AppData.ImportLegacyAsync(production, updateOptions);
    Console.WriteLine($"{Spiga.Core.Plural.Of(ran, "mise à jour appliquée", "mises à jour appliquées")} ; base en version {Migrator.CurrentVersion}.");
    // Once every PC runs 2.1 (see DatabaseUpdateTool): planning, note and
    // shared settings move from stats to the application database.
    if (args.Contains("--switch-plant-data", StringComparer.OrdinalIgnoreCase))
        foreach (var line in await PlantDataLocation.SwitchToApplicationAsync(
                     AppData.ConnectionFor(updateOptions), production, Environment.UserName, Console.WriteLine))
            Console.WriteLine(line);
    var place = (await PlantDataLocation.ReadAsync(AppData.ConnectionFor(updateOptions)))?.Mode ?? PlantDataMode.Application;
    Console.WriteLine("Planification, note et réglages partagés : " + AppData.Describe(place) + ".");
    return;
}

// Before the first page. Tried again as long as the application database does
// not answer (SQL Server still starting after a restart of the server).
start = new SiteStart(async () =>
{
    // Demonstration: its databases, caught up to now.
    if (player != null)
    {
        player.Install();
        await player.AdvanceAsync();
    }
    await app.Services.GetRequiredService<AppDb>().CheckReachableAsync();
    var migrator = app.Services.GetRequiredService<Migrator>();
    await migrator.MigrateAsync();
    if (migrator.Warning != null)
        app.Logger.LogWarning("{Warning}", migrator.Warning);
    // What versions up to 2.0 wrote in stats (planning, shared settings, note):
    // copied once into the application database, stats being only read now.
    await AppData.ImportLegacyAsync(production, appDb);

    // The site's shared settings (nominal rates, TRS targets, teams), as the
    // desktop dashboard pulls them (application database).
    await new SharedSettingsSync(new SharedSettingsRepository(AppData.ConnectionFor(appDb), production), productionSettings, new SettingsService()).PullAsync();
}, retryEvery: TimeSpan.FromSeconds(5));
// Well under the 2 minutes IIS leaves a site to start.
await start.BeginAsync(patience: TimeSpan.FromSeconds(30), app.Lifetime.ApplicationStopping);

// Under IIS the application's path (/demo) comes with the request. Elsewhere,
// to try the site under a path: Spiga:PathBase.
if (app.Configuration["Spiga:PathBase"] is { Length: > 0 } pathBase)
{
    app.UsePathBase(pathBase);
    app.UseRouting();
}
// "/demo" is not under "/demo/", which every link of the page starts from.
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (request.PathBase.HasValue && !request.Path.HasValue && HttpMethods.IsGet(request.Method))
        context.Response.Redirect(request.PathBase + "/" + request.QueryString);
    else
        await next();
});

// Browser security headers on every answer (pages, scripts, files):
//  - the Content-Security-Policy lets the page run only the site's own
//    scripts (no inline script, no onclick= attribute: spiga.js handles
//    those) and talk only to its own server (the Blazor websocket included).
//    Inline styles stay allowed: Blazor and the charts set style attributes.
//    Pictures may be data: (document slides) or blob: (downloads).
//  - no MIME sniffing, no address sent to other sites, no camera, microphone
//    or location.
app.Use(async (context, next) =>
{
    var host = context.Request.Host.Value;
    var headers = context.Response.Headers;
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        $"font-src 'self' data:; connect-src 'self' ws://{host} wss://{host}; object-src 'none'; base-uri 'self'; " +
        "form-action 'self'; frame-ancestors 'self'";
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "same-origin";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    await next();
});

// Not ready: every address answers 503, /health included (the deployment
// script and the open pages wait for its 200).
app.Use(async (context, next) =>
{
    if (start.IsReady)
    {
        await next();
        return;
    }
    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.RetryAfter = "5";
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.WriteAsync(SiteStart.Page);
});

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStaticFiles();
app.UseAntiforgery();
// For the open pages after a deployment (spiga.js) and the deployment
// script: answers 200 only once this version is running. While the site is
// offline (app_offline.htm) IIS answers 503 instead. Says nothing else.
app.MapGet("/health", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Text("ok");
});

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(typeof(Routes).Assembly);

app.Run();
