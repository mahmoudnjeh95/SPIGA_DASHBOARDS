using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Services;

public enum SharedSaveOutcome { Unchanged, Saved, Conflict, Failed }

public record SharedSaveResult(SharedSaveOutcome Outcome, string Message = "")
{
    // Conflict: what is in the base now, and who saved it. Saved: the new
    // version. Null when the base could not be read.
    public SharedCopy? Latest { get; init; }
}

// The shared settings as someone opened them: their own copy, and the version
// a save must still find in the base.
public sealed record SharedCopy(SharedSettings Settings, int Version, string UpdatedBy = "", DateTime? UpdatedAt = null);

// Keeps SharedSettings in step with the other PCs: pulled at startup, at each
// data refresh and before Parametres opens; pushed by Parametres > Enregistrer.
// settings.json keeps the last copy received, for a start without the base.
public class SharedSettingsSync
{
    private const string SharedPart = "les cadences, pauses, seuil d'arrêt, équipes, TRS cibles, diapositives et couleurs";

    private readonly SharedSettingsRepository _repository;
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    // The main deck, the TV deck and Parametres share one AppSettings.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _unread;
    // The shared settings as last received or saved: a window opened on
    // anything else was opened before someone else's save.
    private string? _received;
    // A conflict already told: saving again replaces, as its message says.
    private (string Snapshot, int Version)? _told;

    public SharedSettingsSync(SharedSettingsRepository repository, AppSettings settings, SettingsService settingsService)
    {
        _repository = repository;
        _settings = settings;
        _settingsService = settingsService;
    }

    // Forget the schema check after a database switch (Parametres).
    public void Reset()
    {
        _received = null;
        _repository.Reset();
    }

    // Applies the shared settings when another PC saved newer ones. Never
    // throws: a base down is reported by the dashboard's own checks.
    public async Task PullAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var version = await _repository.GetVersionAsync();
            _unread = null;
            if (version == 0 || version == _settings.SharedSettingsVersion)
            {
                _received ??= SharedSettings.Serialize(_settings);
                return;
            }
            if (await _repository.GetAsync() is { } row)
                Apply(row);
        }
        catch (Exception ex)
        {
            // Checked every 30 s: the same failure is logged once.
            if (_unread != ex.Message)
                AppLogger.Log($"Paramètres partagés non lus : {ex.Message}");
            _unread = ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    // For an editor (web Paramètres): the values as last saved, with their
    // version. Each editor has its own: _settings and its version belong to
    // the whole site, and move when anyone saves.
    public async Task<SharedCopy> OpenAsync()
    {
        await PullAsync();
        await _gate.WaitAsync();
        try
        {
            return new SharedCopy(SharedSettings.From(_settings).CompletedWith(_settings), _settings.SharedSettingsVersion);
        }
        finally
        {
            _gate.Release();
        }
    }

    // What carries this team name (confirmation of a rename), and the postes
    // that already have a sheet under both names.
    public Task<IReadOnlyList<TeamUse>> UsesOfTeamAsync(string team) => _repository.UsesOfTeamAsync(team);

    public Task<long> ClashingSheetsAsync(TeamRename rename) => _repository.ClashingSheetsAsync(rename);

    // Saves what an editor wants, only if the base still has the version it
    // opened (checked by the UPDATE itself). Nothing of the site changes
    // before the base has accepted. Refused: Latest says what the base has
    // and who saved it. Audited, one row per value, in the name of author.
    public async Task<SharedSaveResult> SaveAsync(SharedCopy opened, SharedSettings wanted, ChangeAuthor author,
        IReadOnlyList<TeamRename>? renames = null, Func<string, string>? nameOf = null)
    {
        var json = wanted.ToJson();
        var changes = SharedSettingsChanges.Between(opened.Settings, wanted, nameOf);
        if (changes.Count == 0)
            return new(SharedSaveOutcome.Unchanged);
        await _gate.WaitAsync();
        try
        {
            var who = author.Name.Trim().Length > 0 && author.Name != author.Login ? $"{author.Name} ({author.Login})" : author.Login;
            var version = await _repository.SaveAsync(json, opened.Version, who, author, changes, renames ?? Array.Empty<TeamRename>());
            var row = version is int saved
                ? new SharedSettingsRow { Version = saved, Json = json, UpdatedAt = DateTime.Now, UpdatedBy = who }
                : await _repository.GetAsync();
            if (row != null)
                Apply(row);
            var latest = row == null || SharedSettings.Deserialize(row.Json) is not { } settings ? null
                : new SharedCopy(settings.CompletedWith(_settings), row.Version, row.UpdatedBy, row.UpdatedAt);
            return new(version == null ? SharedSaveOutcome.Conflict : SharedSaveOutcome.Saved) { Latest = latest };
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Paramètres partagés non enregistrés : {ex}");
            return new(SharedSaveOutcome.Failed, ex switch
            {
                PartialRenameException => ex.Message,
                InvalidOperationException => "Rien n'a été enregistré : " + ex.Message,
                _ => $"Rien n'a été enregistré : la base de données a refusé ou ne répond pas. Votre saisie est toujours là, réessayez dans un instant.",
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    // After Parametres changed _settings. snapshotAtOpen = SharedSettings.Serialize
    // when the window opened: unchanged values send nothing, and a save that
    // can't reach the base (or comes after another PC's) puts them back, so
    // this PC never computes with values the others don't have.
    // Used by the desktop's own Paramètres window and by « Cibles à vérifier ».
    // author: written in the audit trail, one row per value (null: none).
    public async Task<SharedSaveResult> PushAsync(string snapshotAtOpen, ChangeAuthor? author = null)
    {
        // Together, before anything is awaited: the version these values were
        // read at. Taken later, it could be the one of a save made meanwhile,
        // and this one would silently erase it.
        var expected = _settings.SharedSettingsVersion;
        var opened = SharedSettings.Deserialize(snapshotAtOpen)?.CompletedWith(_settings);
        var notice = opened == null || expected == 0 ? "" : KeepThePast(opened);
        var json = SharedSettings.Serialize(_settings);
        if (json == snapshotAtOpen && !await BaseLacksSlidesAsync())
            return new(SharedSaveOutcome.Unchanged, notice);

        await _gate.WaitAsync();
        try
        {
            var changes = author == null || opened == null ? new() : SharedSettingsChanges.Between(opened, SharedSettings.Deserialize(json)!);
            // Refreshed while the window was open: the version moved on here
            // too, only the values it was opened with tell.
            var stale = expected > 0 && _received != null && _received != snapshotAtOpen && _told != (snapshotAtOpen, expected);
            var newVersion = stale ? null : await _repository.SaveAsync(json, expected, Environment.MachineName, author, changes, Array.Empty<TeamRename>());
            if (newVersion is int version)
            {
                _settings.SharedSettingsVersion = version;
                _received = json;
                AppLogger.Log($"Paramètres partagés enregistrés (version {version}).");
                return new(SharedSaveOutcome.Saved, notice);
            }

            Restore(snapshotAtOpen);
            var row = await _repository.GetAsync();
            if (row != null)
                Apply(row);
            _told = (snapshotAtOpen, _settings.SharedSettingsVersion);
            var who = row == null ? "un autre poste" : $"{row.UpdatedBy} le {row.UpdatedAt:dd/MM à HH:mm}";
            return new(SharedSaveOutcome.Conflict,
                $"Modifiés entre-temps sur {who}, {SharedPart} gardent la version de ce poste-là : vos changements de ces réglages n'ont pas été enregistrés (le reste l'est). "
                + "Annulez puis rouvrez Paramètres pour voir la version à jour, ou enregistrez à nouveau pour la remplacer par la vôtre.");
        }
        catch (Exception ex)
        {
            Restore(snapshotAtOpen);
            AppLogger.Log($"Paramètres partagés non enregistrés : {ex}");
            return new(SharedSaveOutcome.Failed,
                $"Base inaccessible : {SharedPart}, partagés entre les postes, n'ont pas été enregistrés (le reste l'est). "
                + $"Réessayez une fois la connexion rétablie.");
        }
        finally
        {
            _gate.Release();
        }
    }

    // The desktop window knows neither the effective date of a rotation nor
    // what a team's name carries: its new rotation starts with today's
    // production day (the days before keep theirs), and its team names are
    // not changed. What the user must be told, or "".
    private string KeepThePast(SharedSettings opened)
    {
        var (old, now) = (opened.TeamRotation, _settings.TeamRotation);
        var notice = "";
        if (!old.TeamNames.SequenceEqual(now.TeamNames))
        {
            now.TeamNames = old.TeamNames;
            notice = "Les noms des équipes n'ont pas été changés : une équipe se renomme dans Paramètres du site SPIGA Suivi Production, "
                     + "qui renomme aussi ses comptes, son personnel, ses pointages et ses déchets.";
        }
        if (!old.SameRoster(now.RotationStartDate, now.Pattern) && (now.Earlier?.Count ?? 0) == (old.Earlier?.Count ?? 0))
        {
            var clock = DateTime.Now;
            var today = TeamScheduleService.GetShiftDate(clock, KpiCalculator.CurrentShiftId(clock));
            now.Earlier = old.EarlierBefore(today);
            notice += (notice.Length > 0 ? " " : "") + $"La nouvelle rotation s'applique à partir du {today:dd/MM/yyyy} : les jours d'avant gardent la leur "
                      + "(autre date d'effet : Paramètres du site).";
        }
        return notice;
    }

    private void Apply(SharedSettingsRow row)
    {
        if (SharedSettings.Deserialize(row.Json) is not { } shared)
        {
            AppLogger.Log($"Paramètres partagés illisibles (version {row.Version}), ignorés.");
            return;
        }
        shared.ApplyTo(_settings);
        _settings.SharedSettingsVersion = row.Version;
        _received = SharedSettings.Serialize(_settings);
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only this PC's copy: read again from the base at the next start.
            // The save itself is done (or refused), and must be said as it is.
            AppLogger.Log($"Paramètres partagés : copie locale non écrite : {ex.Message}");
        }
        AppLogger.Log($"Paramètres partagés appliqués (version {row.Version}, enregistrés par {row.UpdatedBy} le {row.UpdatedAt:dd/MM HH:mm}).");
    }

    // The base copy was saved by a version before 1.5.13, without the slide
    // rotation: Enregistrer then sends this PC's even unchanged, so the
    // others get it. Only when this PC is up to date, so it can't overwrite.
    private async Task<bool> BaseLacksSlidesAsync()
    {
        try
        {
            var row = await _repository.GetAsync();
            return row != null && row.Version == _settings.SharedSettingsVersion
                && SharedSettings.Deserialize(row.Json) is { Slides: null };
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void Restore(string snapshot) => SharedSettings.Deserialize(snapshot)?.ApplyTo(_settings);
}
