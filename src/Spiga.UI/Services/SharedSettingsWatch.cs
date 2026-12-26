using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// What another process saved in Paramètres (a desktop PC, another copy of
// the site) reaches every screen within a minute, whoever is looking: the
// version of the shared settings is read again every 30 s, with the names of
// the machines (saved apart, without a new version). Two very small reads;
// everything else is only read again when one of them changed. The web host
// runs it (Spiga.Web, SharedSettingsTimer); the desktop dashboard has its own.
public sealed class SharedSettingsWatch(SharedSettingsSync shared, AppSettings settings, ProductionRepository repository, PlantData plant)
{
    private string? _names;
    private string? _failure;

    // True: something had changed, and what was worked out before is forgotten.
    // Never throws: a base down is told by the screens.
    public async Task<bool> CheckAsync()
    {
        var version = settings.SharedSettingsVersion;
        await shared.PullAsync();
        var changed = settings.SharedSettingsVersion != version;
        try
        {
            var names = string.Join("\n", (await repository.GetMachinesAsync()).Select(m => $"{m.MachineId}|{m.MachineName}|{m.Sector}|{m.IsActive}"));
            if (_names != null && _names != names)
                changed = true;
            _names = names;
            _failure = null;
        }
        catch (Exception ex)
        {
            // Every 30 s: the same failure is logged once.
            if (_failure != ex.Message)
                AppLogger.Log("Noms des machines non vérifiés : " + ex.Message);
            _failure = ex.Message;
        }
        if (changed)
        {
            plant.ForgetMachines();
            DashboardDeckService.ForgetFigures();
        }
        return changed;
    }
}
