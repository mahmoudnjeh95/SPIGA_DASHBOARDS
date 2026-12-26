using System.Globalization;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.UI.Services;

// Administration > Paramètres (web and desktop): what was the WPF
// Paramètres window (SettingsViewModel). The shared part (cadences, pauses,
// stop threshold, teams, TRS targets, weight limits, colours, stop bar, slide
// rotation, machine names) is saved in the database for every PC and the
// web site; the rest (connection, machines shown, slide document, stop
// alert, refresh) only concerns the PC the desktop application runs on
// (IStationHost), and is not offered in a browser.
public sealed record TargetControl(string Label, IReadOnlyList<double> Accepted, double? Current, double? Received, string Css, string Text);

public sealed class StationSettingsEditor(
    AppSettings settings, SettingsService settingsService, SharedSettingsSync shared, ProductionRepository repository, IDesktopBridge desktop)
{
    public static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    // The shared part and its version when this form was filled: a save is
    // refused if anyone saved since (SharedSettingsSync.SaveAsync).
    private SharedCopy _opened = new(new SharedSettings(), 0);
    // The form as it was filled, read back: what differs from it is what the
    // user changed, and only that is saved (a value the form rounds, or a
    // machine it does not list, is left alone).
    private SharedSettings _formAtOpen = new();
    private readonly Dictionary<SettingsTab, string> _typedAtOpen = new();
    private List<Machine> _activeMachines = new();

    public IStationHost? Station => desktop.Station;

    // ---- the form ----

    // Connexion (desktop only). Password blank = keep the saved one.
    public DatabaseProvider Provider { get; set; }
    public string Host { get; set; } = "";
    public string Database { get; set; } = "";
    public SqlAuthMode AuthMode { get; set; }
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    public List<MachineSettingsRow> Machines { get; } = new();
    public List<RateRow> Rates { get; } = new();
    public List<BreakRow> Breaks { get; } = new();
    public string StopThreshold { get; set; } = "";
    public string[] TeamNames { get; } = new string[4];
    public DateTime RotationStart { get; set; }
    // The production day a changed rotation starts on: the days before keep
    // the one they were worked with.
    public DateTime RotationFrom { get; set; }
    // The day the rotation saved last starts on, to be corrected; null = the
    // only one known (nothing to correct).
    public DateTime? SavedFrom
    {
        get => _savedFrom;
        set
        {
            if (value == null)
                return;
            if (RotationFrom == _savedFrom)
                RotationFrom = value.Value;
            _savedFrom = value;
        }
    }
    private DateTime? _savedFrom;
    // The rotation saved last, not started yet, is taken back.
    public bool RotationCancelled { get; private set; }
    public bool CanCancelRotation => !RotationCancelled && SavedRotation.LastStart() > Today;
    // The user's own change of the rotation could not be put back on what
    // somebody else saved: said on the tab.
    public string? RotationNotice { get; private set; }
    public TeamRotationSettings SavedRotation => _opened.Settings.TeamRotation;
    public List<RosterDay> Roster { get; } = new();
    // Rotation of the kiosk application (by sector) and of the web dashboard
    // and TV screen (by line): two decks, two orders.
    public List<SlideRow> Slides { get; } = new();
    public List<SlideRow> WebSlides { get; } = new();
    public int SlideDurationSeconds { get; set; }
    public StopAlertDisplay WebStopAlert { get; set; }

    // Paramètres > Lignes (web dashboard).
    public List<LineRow> Lines { get; } = new();

    // Desktop only.
    public int DataRefreshMinutes { get; set; }
    public bool ShowStopAlerts { get; set; }
    public bool ResetStopAlertPosition { get; set; }
    public string PdfDocumentPath { get; set; } = "";

    public ColorFields Colors { get; private set; } = new();
    public TickerFields Ticker { get; private set; } = new();

    // Cadences: the target each active machine is set on now, against the
    // accepted ones (the saved cadences). Empty while stats is out of reach.
    public IReadOnlyList<TargetControl> Targets { get; private set; } = Array.Empty<TargetControl>();

    // What is wrong, per tab (shown on that tab).
    public Dictionary<SettingsTab, string> Problems { get; } = new();

    // Every field refused by the last Validate(): the row it is in (the
    // editor itself for a single setting) and the name of its property.
    private Dictionary<(object Row, string Field), (SettingsTab Tab, string Message)> FieldErrors { get; } = new(new ByReference());

    public string? ErrorOf(object row, string field) => FieldErrors.TryGetValue((row, field), out var e) ? e.Message : null;

    // What is marked follows what is typed: a field corrected is no longer red.
    public void Recheck()
    {
        if (FieldErrors.Count > 0)
            Validate();
    }

    public IReadOnlyList<string> ErrorsOf(SettingsTab tab) => FieldErrors.Values.Where(e => e.Tab == tab).Select(e => e.Message).Distinct().ToList();

    // Two equal rows are still two rows.
    private sealed class ByReference : IEqualityComparer<(object Row, string Field)>
    {
        public bool Equals((object Row, string Field) a, (object Row, string Field) b) => ReferenceEquals(a.Row, b.Row) && a.Field == b.Field;
        public int GetHashCode((object Row, string Field) key) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Row), key.Field);
    }

    // Machines of the database, by id: the cadence table names them.
    public IEnumerable<(string Id, string Label)> MachineChoices
        => Machines.Select(m => (m.MachineId, m.Label))
            .Concat(Rates.Select(r => r.MachineId).Where(id => id.Length > 0 && Machines.All(m => m.MachineId != id)).Distinct().Select(id => (id, id)));

    // ---- load ----

    public async Task LoadAsync()
    {
        // Edit the shared settings as the other PCs last saved them.
        var opened = await shared.OpenAsync();

        Provider = settings.Provider;
        Host = settings.SqlServer.Host;
        Database = settings.SqlServer.Database;
        AuthMode = settings.SqlServer.AuthMode;
        Username = settings.SqlServer.Username;
        Password = "";
        ShowStopAlerts = settings.ShowStopAlerts;
        ResetStopAlertPosition = false;
        DataRefreshMinutes = settings.DataRefreshIntervalMinutes;
        PdfDocumentPath = settings.PdfDocumentPath;
        await OpenAsync(opened);
    }

    // The form on these settings: what is typed is compared with them.
    private async Task OpenAsync(SharedCopy opened)
    {
        _opened = opened;
        Problems.Clear();
        List<Machine>? machines = null;
        try
        {
            machines = await repository.GetMachinesAsync();
            if (machines.Count == 0)
                Problems[SettingsTab.Machines] = "Aucune machine trouvée.";
        }
        catch (Exception ex)
        {
            Problems[SettingsTab.Machines] = PlainError.Of(ex, "Liste des machines non lue");
        }
        Machines.Clear();
        _activeMachines = machines?.Where(m => m.IsActive).ToList() ?? new();
        foreach (var machine in machines ?? new())
            Machines.Add(new MachineSettingsRow
            {
                MachineId = machine.MachineId, OriginalName = machine.MachineName, Name = machine.MachineName, Sector = machine.Sector,
                Visible = !settings.HiddenMachineIds.Contains(machine.MachineId),
            });
        RotationNotice = null;
        ResetRotation();
        Fill(opened.Settings);
        MarkSaved();
    }

    private static DateTime Today => TeamScheduleService.GetShiftDate(DateTime.Now, KpiCalculator.CurrentShiftId(DateTime.Now));

    private void ResetRotation()
    {
        RotationCancelled = false;
        _savedFrom = SavedRotation.LastStart();
        // A rotation to come: changing the planning changes that one.
        RotationFrom = _savedFrom > Today ? _savedFrom.Value : Today.AddDays(1);
    }

    // The planning of the rotation before comes back in the form.
    public void CancelRotation()
    {
        if (!CanCancelRotation)
            return;
        ResetRotation();
        RotationCancelled = true;
        RotationFrom = Today.AddDays(1);
        LoadRotation(BaseRotation());
    }

    public void KeepRotation()
    {
        ResetRotation();
        LoadRotation(SavedRotation);
    }

    private void LoadRotation(TeamRotationSettings r)
    {
        RotationStart = r.RotationStartDate;
        LoadRoster(r.Pattern);
    }

    private void MarkSaved()
    {
        var problems = Problems.ToDictionary(p => p.Key, p => p.Value);
        _formAtOpen = Read();
        foreach (var tab in Enum.GetValues<SettingsTab>())
            _typedAtOpen[tab] = Typed(tab);
        // Reading the form back is no check: nothing was typed yet.
        Problems.Clear();
        FieldErrors.Clear();
        foreach (var (tab, text) in problems)
            Problems[tab] = text;
    }

    // Every field of the shared part, from these settings.
    private void Fill(SharedSettings s)
    {
        SlideDurationSeconds = s.SlideDurationSeconds ?? settings.SlideDurationSeconds;
        WebStopAlert = s.WebStopAlertOver(settings.WebStopAlert);
        for (var i = 0; i < 4; i++)
            TeamNames[i] = s.TeamRotation.TeamNames.ElementAtOrDefault(i) ?? "";
        LoadRotation(s.TeamRotation);

        Rates.Clear();
        foreach (var entry in s.NominalRates.OrderBy(r => r.MachineId).ThenBy(r => r.WeightGrams))
            Rates.Add(new RateRow
            {
                MachineId = entry.MachineId ?? "",
                Weight = Format(entry.WeightGrams),
                Rate = entry.RatePerMinute > 0 ? Format(entry.RatePerMinute) : "",
                Tare = entry.TareGrams > 0 ? Format(entry.TareGrams) : "",
            });

        Breaks.Clear();
        foreach (var b in s.PlannedBreaks.OrderBy(b => b.Start))
            Breaks.Add(new BreakRow { Start = FormatTime(b.Start), Duration = b.DurationMinutes.ToString(CultureInfo.InvariantCulture) });
        StopThreshold = s.StopThresholdMinutes.ToString(CultureInfo.InvariantCulture);

        ResetColors(s.Colors);
        ResetTicker(s.StopTicker);
        Lines.Clear();
        Lines.AddRange((s.DashboardLines ?? new()).Select(LineRow.Of));
        foreach (var row in Machines)
            FillMachine(row, s);
        LoadSlides(s.Slides ?? new());
        LoadWebSlides(s.WebSlides ?? new(), s.DashboardLines ?? new());
    }

    private static void FillMachine(MachineSettingsRow row, SharedSettings s)
    {
        var band = s.MachineWeightBands?.GetValueOrDefault(row.MachineId) ?? WeightBand.Default;
        row.TrsTarget = s.MachineTrsTargets.TryGetValue(row.MachineId, out var target) ? Format(target) : "";
        row.TrsTolerance = s.MachineTrsTolerances?.TryGetValue(row.MachineId, out var tolerance) == true ? Format(tolerance) : "";
        row.OverGood = Format(band.OverGood);
        row.OverWarning = Format(band.OverWarning);
        row.UnderWarning = Format(band.UnderWarning);
        row.UnderBad = Format(band.UnderBad);
    }

    // "Actualiser la liste": the machines added to the database since, and
    // the names others gave. What is typed stays.
    public async Task LoadMachinesAsync()
    {
        var typed = Changes();
        var names = Renamed().ToDictionary(m => m.MachineId, m => m.Name);
        var hidden = Machines.Where(m => !m.Visible).Select(m => m.MachineId).ToHashSet();
        var rotation = TypedRotation();
        if (Validate() != null)
            throw new InvalidOperationException("corrigez d'abord les valeurs signalées, pour ne pas les perdre.");
        await OpenAsync(_opened);
        Retype(typed, names, rotation);
        foreach (var m in Machines)
            m.Visible = Station == null ? m.Visible : !hidden.Contains(m.MachineId);
    }

    // The user's changes put back on top of the settings just opened.
    private void Retype(IReadOnlyList<SharedChange> changes, IReadOnlyDictionary<string, string> names, RotationTyped rotation)
    {
        var merged = _opened.Settings.Clone();
        foreach (var change in changes)
            change.Apply(merged);
        Fill(merged);
        PutBack(rotation);
        foreach (var m in Machines)
            if (names.TryGetValue(m.MachineId, out var name))
                m.Name = name;
    }

    // What is typed about the rotation, on top of the one it was typed for.
    private sealed record RotationTyped(string Saved, DateTime From, DateTime? SavedFrom, bool Moved, bool Cancelled);

    private RotationTyped TypedRotation() => new(Identity(SavedRotation), RotationFrom, SavedFrom, RotationMoved, RotationCancelled);

    private static string Identity(TeamRotationSettings r)
        => System.Text.Json.JsonSerializer.Serialize(new { r.RotationStartDate, r.Pattern, Earlier = r.Earlier ?? new() });

    private void PutBack(RotationTyped typed)
    {
        if (typed.Saved == Identity(SavedRotation))
        {
            _savedFrom = typed.SavedFrom;
            RotationCancelled = typed.Cancelled;
        }
        else if (typed.Moved || typed.Cancelled)
        {
            // It was about a rotation that is no longer the saved one.
            KeepRotation();
            RotationNotice = "La rotation a été changée par quelqu'un d'autre : votre correction de la rotation n'est pas remise. Vérifiez la rotation ci-dessous.";
            return;
        }
        RotationFrom = typed.From;
    }

    public async Task LoadTargetsAsync()
    {
        var targets = new List<TargetControl>();
        try
        {
            foreach (var machine in _activeMachines.ToList())
            {
                var production = (await repository.GetLatestStatusAsync(machine.MachineId))?.CurrentProduction;
                var set = production?.ReceivedTarget ?? production?.TargetNetWeight;
                var (css, text) = set is not > 0 ? ("", "Sans données")
                    : production!.ReceivedTarget != null ? ("ok", "Cible choisie")
                    : production.TargetPending && settings.IsAcceptedTarget(machine.MachineId, set.Value) ? ("warn", "Non conforme au poids mesuré")
                    : settings.IsAcceptedTarget(machine.MachineId, set.Value) ? ("ok", "Acceptée") : ("warn", "Non enregistrée");
                targets.Add(new TargetControl(machine.MachineName, settings.AcceptedTargets(machine.MachineId),
                    set > 0 ? production!.TargetNetWeight : null, production?.ReceivedTarget, css, text));
            }
        }
        catch (Exception ex)
        {
            targets.Clear();
            AppLogger.Log("Paramètres, cibles en cours illisibles : " + ex.Message);
        }
        Targets = targets;
    }

    // ---- table rows ----

    public void AddRosterDay() => Roster.Add(new RosterDay { CycleDay = Roster.Count });

    public void RemoveRosterDay()
    {
        if (Roster.Count > 1)
            Roster.RemoveAt(Roster.Count - 1);
    }

    private void LoadRoster(List<TeamRosterEntry> pattern)
    {
        Roster.Clear();
        var cycle = pattern.Count == 0 ? 4 : pattern.Max(p => p.CycleDay) + 1;
        for (var day = 0; day < cycle; day++)
            Roster.Add(new RosterDay
            {
                CycleDay = day,
                Matin = pattern.FirstOrDefault(p => p.CycleDay == day && p.ShiftId == 1)?.TeamIndex ?? -1,
                Soir = pattern.FirstOrDefault(p => p.CycleDay == day && p.ShiftId == 2)?.TeamIndex ?? -1,
                Nuit = pattern.FirstOrDefault(p => p.CycleDay == day && p.ShiftId == 3)?.TeamIndex ?? -1,
            });
    }

    public void AddRate() => Rates.Add(new RateRow());

    // Copies a row for another machine: the usual way to set a machine's own
    // cadence / sachet vide from the "Toutes" values.
    public void DuplicateRate(RateRow row)
        => Rates.Insert(Rates.IndexOf(row) + 1, new RateRow { MachineId = row.MachineId, Weight = row.Weight, Rate = row.Rate, Tare = row.Tare });

    public void AddBreak() => Breaks.Add(new BreakRow { Duration = "20" });

    // Every slide of the deck (all active machines, document included even
    // with none chosen yet), in the saved order.
    private void LoadSlides(IReadOnlyList<SlideSetting> saved)
    {
        Slides.Clear();
        var names = _activeMachines.ToDictionary(m => m.MachineId, m => m.MachineName);
        var catalog = SlideDeck.Default(_activeMachines, PdfDocumentPath, listPdf: true);
        foreach (var slide in SlideDeck.Arrange(catalog, saved))
        {
            var setting = saved.FirstOrDefault(s => s.Key == slide.Key);
            Slides.Add(new SlideRow
            {
                Key = slide.Key,
                Label = SlideDeck.Label(slide, id => names.GetValueOrDefault(id, id)),
                Enabled = setting?.Enabled ?? true,
                Duration = setting?.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? "",
            });
        }
    }

    // The web deck as the lines last saved make it (lines edited in the
    // Lignes tab show here once saved).
    private void LoadWebSlides(IReadOnlyList<SlideSetting> saved, List<DashboardLine> lines)
    {
        WebSlides.Clear();
        var names = _activeMachines.ToDictionary(m => m.MachineId, m => m.MachineName);
        // The document slide always listed: its place can be set before a PDF is imported.
        var catalog = WebDeck.Default(_activeMachines, _activeMachines, lines, document: true);
        foreach (var slide in WebDeck.Arrange(catalog, saved))
        {
            var setting = saved.FirstOrDefault(s => s.Key == slide.Key);
            WebSlides.Add(new SlideRow
            {
                Key = slide.Key,
                Label = WebDeck.Label(slide, id => names.GetValueOrDefault(id, id), lines),
                Enabled = setting?.Enabled ?? true,
                Duration = setting?.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? "",
            });
        }
    }

    public static void MoveSlide(List<SlideRow> list, SlideRow row, int offset)
    {
        var from = list.IndexOf(row);
        var to = from + offset;
        if (from < 0 || to < 0 || to >= list.Count)
            return;
        list.RemoveAt(from);
        list.Insert(to, row);
    }

    public void ResetSlides() => LoadSlides(Array.Empty<SlideSetting>());

    public void ResetWebSlides() => LoadWebSlides(Array.Empty<SlideSetting>(), _opened.Settings.DashboardLines ?? new());

    public void AddLine() => Lines.Add(new LineRow { Sector = SlideDeck.SectorOrder[0] });

    // In no line of the dashboard yet.
    public IReadOnlyList<MachineSettingsRow> FreeMachines
        => Machines.Where(m => Lines.All(l => !WebDeck.Split(l.Machines).Contains(m.MachineId, StringComparer.OrdinalIgnoreCase))).ToList();

    public void AddToLine(LineRow row, string? machineId)
    {
        if (!string.IsNullOrEmpty(machineId))
            row.Machines = string.Join(", ", WebDeck.Split(row.Machines).Append(machineId));
    }

    // The same target typed for a whole sector ("" = every machine); saved
    // with the rest of the form.
    public void SetTargets(string sector, string target)
    {
        foreach (var m in Machines.Where(m => sector.Length == 0 || m.Sector == sector))
            m.TrsTarget = target.Trim();
    }

    public void MoveLine(LineRow row, int offset)
    {
        var from = Lines.IndexOf(row);
        var to = from + offset;
        if (from < 0 || to < 0 || to >= Lines.Count)
            return;
        Lines.RemoveAt(from);
        Lines.Insert(to, row);
    }

    // The names a line's machine ids stand for ("RIC 2 PL · STV 3 PL"),
    // unknown ids flagged.
    public string LinePreview(LineRow row)
        => string.Join(" · ", WebDeck.Split(row.Machines).Select(id =>
            Machines.FirstOrDefault(m => string.Equals(m.MachineId, id, StringComparison.OrdinalIgnoreCase)) is { } m ? m.Label : $"{id} (inconnue)"));

    public void ResetColors(ColorThresholds? c = null)
    {
        c ??= new ColorThresholds();
        Colors = new ColorFields
        {
            TrsWarning = Format(c.TrsWarningPercentOfTarget),
            AvailabilityGood = Format(c.AvailabilityGood),
            AvailabilityWarning = Format(c.AvailabilityWarning),
            PerformanceGood = Format(c.PerformanceGood),
            PerformanceWarning = Format(c.PerformanceWarning),
            PerformanceHigh = Format(c.PerformanceHigh),
            QualityGood = Format(c.QualityGood),
            QualityWarning = Format(c.QualityWarning),
        };
    }

    public void ResetTicker(StopTickerSettings? t = null)
    {
        t ??= new StopTickerSettings();
        Ticker = new TickerFields
        {
            Speed = t.SpeedPixelsPerSecond.ToString(CultureInfo.InvariantCulture),
            Panne = t.PanneColor,
            Other = t.OtherColor,
            Planned = t.PlannedColor,
            Text = t.TextColor,
        };
    }

    // ---- check and save ----

    // Connexion: the fields as typed (password blank = the saved one).
    public Task<(bool Success, string Message)> TestConnectionAsync()
        => Station?.TestAsync(Provider, new SqlServerSettings
        {
            Host = Host,
            Database = Database,
            AuthMode = AuthMode,
            Username = Username,
            EncryptedPassword = string.IsNullOrEmpty(Password) ? settings.SqlServer.EncryptedPassword : PasswordProtector.Protect(Password),
        }) ?? Task.FromResult((false, "Propre au poste : réglé dans l'application installée."));

    // Every cell checked; the first tab with a problem, or null.
    // Every tab and every field is read (& and not &&): all that is refused
    // is marked at once.
    public SettingsTab? Validate()
    {
        Problems.Clear();
        FieldErrors.Clear();
        var bad = new List<SettingsTab>();
        void Check(SettingsTab tab, bool ok)
        {
            if (!ok)
                bad.Add(tab);
        }
        Check(SettingsTab.Machines, CheckNames() & ParseTrsTargets() != null & ParseTrsTolerances() != null & ParseWeightBands() != null);
        Check(SettingsTab.Lignes, Machines.Count == 0 || ParseLines() != null);
        Check(SettingsTab.Affichage, ParseSlides() != null & ParseWebSlides() != null & ParseDisplay());
        Check(SettingsTab.Cadences, ParseRates() != null);
        Check(SettingsTab.Pauses, ParseBreaks() != null & ParseStopThreshold() != null);
        Check(SettingsTab.Equipes, CheckTeams());
        Check(SettingsTab.Couleurs, ParseColors() != null & ParseTicker() != null);
        return bad.Count == 0 ? null : bad.Min();
    }

    private bool CheckNames()
    {
        var ok = true;
        foreach (var m in Renamed(blankToo: true))
        {
            var name = m.Name.Trim();
            if (name.Length == 0)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.Name), $"Donnez un nom à {m.MachineId} (elle s'appelait « {m.OriginalName} »).");
            else if (name.Length > 100)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.Name), $"Le nom de {m.MachineId} est trop long (100 caractères au plus).");
            else if (Machines.FirstOrDefault(o => o != m && Fold(o.Label) == Fold(name)) is { } twin)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.Name), $"{m.MachineId} et {twin.MachineId} ne peuvent pas avoir le même nom (« {name} ») : on ne les distinguerait plus.");
        }
        return ok;
    }

    private bool CheckTeams()
    {
        var ok = true;
        for (var i = 0; i < 4; i++)
        {
            if (TeamNameProblem(i) is { } problem)
                ok = Refuse(SettingsTab.Equipes, TeamNames, i.ToString(CultureInfo.InvariantCulture), problem);
        }
        if (Roster.Count > 1 && Roster[^1] is { Matin: < 0, Soir: < 0, Nuit: < 0 } && PlanningChanged)
            ok = Refuse(SettingsTab.Equipes, Roster[^1], "", $"Le jour {Roster.Count}, dernier du cycle, n'a aucune équipe : donnez-en une, ou retirez ce jour.");
        bool Valid(DateTime day) => day.Year >= 2020 && day.Date <= Today.AddYears(1);
        const string wrongDate = "Date d'effet de la rotation invalide.";
        if (PlanningChanged && !Valid(RotationFrom))
            ok = Refuse(SettingsTab.Equipes, this, nameof(RotationFrom), wrongDate);
        else if (PlanningChanged && BaseRotation().Earlier?.Where(e => e.Until.Date <= Today && e.Until.Date > RotationFrom.Date).Select(e => (DateTime?)e.Until).Max() is { } started)
            ok = Refuse(SettingsTab.Equipes, this, nameof(RotationFrom), $"Une rotation a commencé le {started:dd/MM/yyyy} : la nouvelle ne peut pas commencer avant, elle l'effacerait.");
        // A wrong date must not erase a rotation that was really worked.
        if (RotationMoved && !Valid(SavedFrom!.Value))
            ok = Refuse(SettingsTab.Equipes, this, nameof(SavedFrom), wrongDate);
        else if (RotationMoved && SavedRotation.WithoutLast().LastStart() is { } before && SavedFrom!.Value.Date <= before)
            ok = Refuse(SettingsTab.Equipes, this, nameof(SavedFrom), $"La rotation d'avant commence le {before:dd/MM/yyyy} : choisissez une date après, pour ne pas la perdre.");
        return ok;
    }

    private string? TeamNameProblem(int i)
    {
        var saved = _opened.Settings.TeamRotation.TeamNames;
        var (name, old) = (TeamNames[i].Trim(), saved.ElementAtOrDefault(i) ?? "");
        if (name.Length == 0)
            // A site with fewer teams: a place left empty from the start.
            return old.Trim().Length == 0 && !Roster.Any(d => d.Matin == i || d.Soir == i || d.Nuit == i) ? null
                : $"Donnez un nom à l'équipe {i + 1}{(old.Length > 0 ? $" (elle s'appelle « {old} »)" : "")}.";
        if (name.Length > 40)
            return $"Le nom « {name} » est trop long (40 caractères au plus).";
        if (Fold(name) == Fold(TeamScheduleService.NoTeam))
            return $"« {name} » désigne les postes sans équipe : choisissez un autre nom.";
        for (var j = 0; j < 4; j++)
        {
            if (j < i && Fold(TeamNames[j]) == Fold(name))
                return $"Deux équipes ne peuvent pas avoir le même nom (« {name} »).";
            // Swapped names: is it the people or the postes that change?
            if (j != i && name != old && Fold(saved.ElementAtOrDefault(j) ?? "") == Fold(name))
                return $"« {name} » est encore le nom de l'équipe {j + 1}. Pour échanger les postes de deux équipes, changez le planning du cycle ; "
                    + "pour échanger leurs noms, passez par un nom provisoire, en deux enregistrements.";
        }
        return null;
    }

    private static string Fold(string text) => Components.GridColumn<string>.Fold(text);

    // ---- what the user changed ----

    private List<TeamRosterEntry> RosterPattern() => Roster.SelectMany(day => new[] { (1, day.Matin), (2, day.Soir), (3, day.Nuit) }
            .Where(x => x.Item2 >= 0)
            .Select(x => new TeamRosterEntry { CycleDay = day.CycleDay, ShiftId = x.Item1, TeamIndex = x.Item2 }))
        .ToList();

    // Three ways to change the rotation: another planning (a new rotation,
    // from RotationFrom), another first day for the one saved, or taking it back.
    public bool RotationChanged => PlanningChanged || RotationMoved || RotationCancelled;
    public bool PlanningChanged => !BaseRotation().SameRoster(RotationStart, RosterPattern());
    public bool RotationMoved => !RotationCancelled && SavedFrom is { } from && from.Date != SavedRotation.LastStart();

    // The saved one, corrected: what another planning comes after.
    private TeamRotationSettings BaseRotation()
        => RotationCancelled ? SavedRotation.WithoutLast() : RotationMoved ? SavedRotation.LastStartingOn(SavedFrom!.Value) : SavedRotation;

    // The rotation as it will be saved.
    public TeamRotationSettings NewRotation()
    {
        var saved = BaseRotation();
        return new()
        {
            TeamNames = TeamNames.Select(n => n.Trim()).ToArray(),
            RotationStartDate = RotationStart.Date,
            Pattern = RosterPattern(),
            Earlier = PlanningChanged ? saved.EarlierBefore(RotationFrom) : saved.Earlier,
        };
    }

    // The production days that change team, whatever the teams are called.
    // GoesOn: and so on after the last one.
    public (IReadOnlyList<DateTime> Days, bool GoesOn) DaysChanged()
    {
        var (old, now) = (SavedRotation, NewRotation());
        now.TeamNames = old.TeamNames;
        var bounds = (old.Earlier ?? new()).Concat(now.Earlier ?? new()).Select(e => e.Until.Date).ToList();
        if (bounds.Count == 0)
            return (Array.Empty<DateTime>(), false);
        var last = bounds.Max();
        // After the last change of rotation both only repeat their cycle.
        var days = Enumerable.Range(0, (last - bounds.Min()).Days + 2 * Math.Max(8, Roster.Count)).Select(i => bounds.Min().AddDays(i))
            .Where(d => Enumerable.Range(1, 3).Any(shift => old.TeamOn(d, shift) != now.TeamOn(d, shift))).ToList();
        return (days, days.Any(d => d >= last));
    }

    // The shared settings as the form says; a cell that cannot be read keeps
    // the value opened (Validate tells).
    private SharedSettings Read()
    {
        var s = _opened.Settings.Clone();
        s.SlideDurationSeconds = SlideDurationSeconds;
        s.SetWebStopAlert(WebStopAlert);
        s.TeamRotation = NewRotation();
        s.NominalRates = ParseRates() ?? s.NominalRates;
        s.PlannedBreaks = ParseBreaks() ?? s.PlannedBreaks;
        s.StopThresholdMinutes = ParseStopThreshold() ?? s.StopThresholdMinutes;
        s.Colors = ParseColors() ?? s.Colors;
        s.StopTicker = ParseTicker() ?? s.StopTicker;
        // Machine list not loaded (base down): the targets, slides and lines stay.
        if (Machines.Count > 0)
        {
            s.MachineTrsTargets = ParseTrsTargets() ?? s.MachineTrsTargets;
            s.MachineTrsTolerances = ParseTrsTolerances() ?? s.MachineTrsTolerances;
            s.MachineWeightBands = ParseWeightBands() ?? s.MachineWeightBands;
            s.Slides = ParseSlides() ?? s.Slides;
            s.WebSlides = ParseWebSlides() ?? s.WebSlides;
            s.DashboardLines = ParseLines() ?? s.DashboardLines;
        }
        return s;
    }

    // Value by value, names of the machines apart (Renamed).
    public List<SharedChange> Changes(Func<string, string>? nameOf = null) => SharedSettingsChanges.Between(_formAtOpen, Read(), nameOf);

    private IEnumerable<MachineSettingsRow> Renamed(bool blankToo = false)
        => Machines.Where(m => m.Name.Trim() != m.OriginalName.Trim() && (blankToo || m.Name.Trim().Length > 0));

    // A tab where something is typed and not saved.
    public bool IsChanged(SettingsTab tab) => _typedAtOpen.TryGetValue(tab, out var saved) && saved != Typed(tab);

    public bool HasChanges => Enum.GetValues<SettingsTab>().Any(IsChanged);

    private string Typed(SettingsTab tab) => System.Text.Json.JsonSerializer.Serialize<object>(tab switch
    {
        SettingsTab.Connexion => new { Provider, Host, Database, AuthMode, Username, Password },
        SettingsTab.Machines => Machines.Select(m => new { m.MachineId, m.Name, m.Visible, m.TrsTarget, m.TrsTolerance, m.OverGood, m.OverWarning, m.UnderWarning, m.UnderBad }),
        SettingsTab.Lignes => Lines,
        SettingsTab.Affichage => new { SlideDurationSeconds, WebStopAlert, ShowStopAlerts, ResetStopAlertPosition, DataRefreshMinutes, PdfDocumentPath, Slides, WebSlides },
        SettingsTab.Cadences => Rates,
        SettingsTab.Pauses => new { StopThreshold, Breaks },
        SettingsTab.Equipes => new { TeamNames, RotationStart, Roster, SavedFrom, RotationCancelled },
        _ => new { Colors, Ticker },
    });

    // ---- a team given another name ----

    // Teams renamed in the form, with what will move. Empty: none. Throws a
    // rule violation when two sheets would become the same.
    public async Task<IReadOnlyList<RenamePreview>> RenamesAsync()
    {
        var list = new List<RenamePreview>();
        foreach (var rename in TeamsRenamed())
        {
            var twice = await shared.ClashingSheetsAsync(rename);
            if (twice > 0)
                throw new Spiga.Core.Security.RuleViolationException(
                    $"« {rename.From} » ne peut pas devenir « {rename.To} » : {Spiga.Core.Plural.Of((int)twice, "poste a", "postes ont")} déjà une feuille de pointage sous les deux noms.");
            list.Add(new RenamePreview(rename, await shared.UsesOfTeamAsync(rename.From),
                string.Equals(rename.From, rename.To, StringComparison.OrdinalIgnoreCase) ? Array.Empty<TeamUse>() : await shared.UsesOfTeamAsync(rename.To)));
        }
        return list;
    }

    private List<TeamRename> TeamsRenamed() => TeamNames
        .Select((name, i) => new TeamRename(SavedRotation.TeamNames.ElementAtOrDefault(i) ?? "", name.Trim()))
        .Where(r => r.From.Trim().Length > 0 && r.To.Length > 0 && r.From != r.To)
        .ToList();

    // ---- save ----

    // Saves the form (Validate first). Only what the user changed is written,
    // and only if nobody saved since the page was opened: otherwise nothing
    // is, the form keeps what is typed, and Conflict says who changed what.
    public async Task<StationSave> SaveAsync(ChangeAuthor author)
    {
        if (Validate() != null)
            throw new InvalidOperationException("Paramètres invalides.");

        var station = Station;
        if (station != null)
            await SaveStationAsync(station);

        var renamed = Renamed().ToList();
        var names = renamed.Count == 0 ? new() : await CurrentNamesAsync();
        var othersNames = renamed.Where(m => names.TryGetValue(m.MachineId, out var now) && now != m.OriginalName.Trim() && now != m.Name.Trim()).ToList();

        var mine = Changes();
        if (othersNames.Count > 0)
            return new StationSave(false, "", Conflict(await shared.OpenAsync(), names));
        var result = new SharedSaveResult(SharedSaveOutcome.Unchanged);
        if (mine.Count > 0)
        {
            var wanted = _opened.Settings.Clone();
            foreach (var change in mine)
                change.Apply(wanted);
            wanted.NominalRates = wanted.NominalRates.OrderBy(r => r.MachineId).ThenBy(r => r.WeightGrams).ToList();
            wanted.PlannedBreaks = wanted.PlannedBreaks.OrderBy(b => b.Start).ToList();
            result = await shared.SaveAsync(_opened, wanted, author, TeamsRenamed());
        }
        settingsService.Save(settings);
        if (result.Outcome == SharedSaveOutcome.Conflict)
            return new StationSave(false, result.Latest == null ? "Quelqu'un d'autre vient d'enregistrer les paramètres : rechargez la page." : "",
                result.Latest == null ? null : Conflict(result.Latest, await CurrentNamesAsync()));
        if (result.Outcome == SharedSaveOutcome.Failed)
            return new StationSave(false, result.Message);

        DashboardDeckService.ForgetFigures();
        AppLogger.Log($"Paramètres enregistrés par {author.Login} ({author.Workstation}).");
        var refused = new List<string>();
        var kept = new Dictionary<string, string>();
        foreach (var machine in renamed)
        {
            try
            {
                await repository.UpdateMachineNameAsync(machine.MachineId, machine.Name.Trim(), author);
            }
            catch (Exception ex)
            {
                kept[machine.MachineId] = machine.Name;
                refused.Add(PlainError.Of(ex, $"{machine.OriginalName} n'a pas été renommée"));
            }
        }
        station?.Applied();
        await OpenAsync(result.Latest ?? await shared.OpenAsync());
        foreach (var m in Machines)
            if (kept.TryGetValue(m.MachineId, out var name))
                m.Name = name;
        return new StationSave(refused.Count == 0, refused.Count == 0 ? "" : (mine.Count > 0 ? "Le reste est enregistré. " : "") + string.Join(" ", refused));
    }

    // This PC's own part. A new connection: the databases switch first, so
    // the shared part goes to the base chosen here.
    private async Task SaveStationAsync(IStationHost station)
    {
        settings.Provider = Provider;
        settings.SqlServer.Host = Host;
        settings.SqlServer.Database = Database;
        settings.SqlServer.AuthMode = AuthMode;
        settings.SqlServer.Username = Username;
        if (!string.IsNullOrEmpty(Password))
            settings.SqlServer.EncryptedPassword = PasswordProtector.Protect(Password);
        settings.ShowStopAlerts = ShowStopAlerts;
        if (ResetStopAlertPosition)
        {
            settings.StopAlertOffsetX = 0;
            settings.StopAlertOffsetY = 0;
        }
        settings.DataRefreshIntervalMinutes = Math.Max(1, DataRefreshMinutes);
        settings.PdfDocumentPath = PdfDocumentPath.Trim();
        if (Machines.Count > 0)
            settings.HiddenMachineIds = Machines.Where(m => !m.Visible).Select(m => m.MachineId).ToList();
        await station.SwitchAsync();
    }

    private async Task<Dictionary<string, string>> CurrentNamesAsync()
        => (await repository.GetMachinesAsync()).GroupBy(m => m.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (g.First().MachineName ?? "").Trim(), StringComparer.OrdinalIgnoreCase);

    // ---- someone else saved meanwhile ----

    private SettingsConflict Conflict(SharedCopy latest, Dictionary<string, string> names)
    {
        string NameOf(string id) => names.GetValueOrDefault(id) is { Length: > 0 } n ? n : Machines.FirstOrDefault(m => m.MachineId == id)?.OriginalName ?? id;
        var theirs = SharedSettingsChanges.Between(_opened.Settings, latest.Settings, NameOf);
        theirs.AddRange(Machines.Where(m => names.TryGetValue(m.MachineId, out var now) && now != m.OriginalName.Trim())
            .Select(m => new SharedChange("nom:" + m.MachineId, "Nom de " + m.MachineId, m.OriginalName, names[m.MachineId], _ => { })));
        var own = Changes(NameOf);
        own.AddRange(Renamed().Select(m => new SharedChange("nom:" + m.MachineId, "Nom de " + m.MachineId, m.OriginalName, m.Name.Trim(), _ => { })));
        return new SettingsConflict(latest, theirs, own);
    }

    // The latest settings, with this user's changes typed again on top of
    // them: to be read and saved. Where both changed the same value, the
    // user's own is in the form (SettingsConflict.Both lists them).
    public async Task ReapplyAsync(SettingsConflict conflict)
    {
        var (names, rotation) = (Renamed().ToDictionary(m => m.MachineId, m => m.Name), TypedRotation());
        var mine = Changes();
        await OpenAsync(conflict.Latest);
        Retype(mine, names, rotation);
    }

    private Dictionary<string, double>? ParseTrsTargets()
    {
        var (targets, ok) = (new Dictionary<string, double>(), true);
        foreach (var m in Machines)
        {
            if (!TryParse(m.TrsTarget, out var target) || target > 100)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.TrsTarget), $"TRS cible invalide pour {m.Label} : « {m.TrsTarget} » (0 à 100 %).");
            else if (target > 0)
                targets[m.MachineId] = target;
        }
        return ok ? targets : null;
    }

    private Dictionary<string, double>? ParseTrsTolerances()
    {
        var (tolerances, ok) = (new Dictionary<string, double>(), true);
        foreach (var m in Machines.Where(m => m.TrsTolerance.Trim().Length > 0))
        {
            if (!TryParse(m.TrsTolerance, out var tolerance) || tolerance > 100)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.TrsTolerance),
                    $"Tolérance invalide pour {m.Label} : « {m.TrsTolerance} » (0 à 100 %, vide = règle de l'onglet Couleurs).");
            else
                tolerances[m.MachineId] = tolerance;
        }
        return ok ? tolerances : null;
    }

    private Dictionary<string, WeightBand>? ParseWeightBands()
    {
        var (bands, ok) = (new Dictionary<string, WeightBand>(), true);
        foreach (var m in Machines)
        {
            double? Read(string text, string what, string field)
            {
                if (text.Trim().Length > 0 && TryParse(text, out var value) && value <= 100)
                    return value;
                ok = Refuse(SettingsTab.Machines, m, field, $"Écart de poids {what} invalide pour {m.Label} : « {text} » (0 à 100 %).");
                return null;
            }
            var overGood = Read(m.OverGood, "au-dessus (vert)", nameof(m.OverGood));
            var overWarning = Read(m.OverWarning, "au-dessus (orange)", nameof(m.OverWarning));
            var underWarning = Read(m.UnderWarning, "en dessous (vert)", nameof(m.UnderWarning));
            var underBad = Read(m.UnderBad, "en dessous (orange)", nameof(m.UnderBad));
            // A side with an unreadable value (null) is already refused.
            var order = $"Écart de poids pour {m.Label} : la limite orange doit être supérieure ou égale à la limite verte, de chaque côté.";
            if (overWarning < overGood)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.OverWarning), order);
            if (underBad < underWarning)
                ok = Refuse(SettingsTab.Machines, m, nameof(m.UnderBad), order);
            if (overGood is { } og && overWarning is { } ow && underWarning is { } uw && underBad is { } ub)
                bands[m.MachineId] = new WeightBand { OverGood = og, OverWarning = ow, UnderWarning = uw, UnderBad = ub };
        }
        return ok ? bands : null;
    }

    private List<SlideSetting>? ParseSlides() => ParseSlides(Slides, _opened.Settings.Slides ?? new(), "");

    private List<SlideSetting>? ParseWebSlides() => ParseSlides(WebSlides, _opened.Settings.WebSlides ?? new(), " (tableau de bord web)");

    private List<DashboardLine>? ParseLines()
    {
        return WebDeck.Parse(Lines, Machines.Select(m => m.MachineId).ToList(),
            (_opened.Settings.DashboardLines ?? new()).SelectMany(l => l.MachineIds).ToList(),
            (row, field, problem) => Refuse(SettingsTab.Lignes, row, field, problem)).Lines;
    }

    private List<SlideSetting>? ParseSlides(List<SlideRow> rows, List<SlideSetting> saved, string deck)
    {
        var (slides, ok) = (new List<SlideSetting>(), true);
        foreach (var row in rows)
        {
            int? seconds = null;
            if (row.Duration.Trim().Length > 0)
            {
                if (!int.TryParse(row.Duration.Trim(), out var value) || value < 1 || value > 3600)
                    ok = Refuse(SettingsTab.Affichage, row, nameof(row.Duration),
                        $"Durée invalide pour « {row.Label} »{deck} : « {row.Duration} » (1 à 3600 s, vide = durée par défaut).");
                seconds = value;
            }
            slides.Add(new SlideSetting { Key = row.Key, Enabled = row.Enabled, DurationSeconds = seconds });
        }
        if (rows.Count > 0 && !rows.Any(r => r.Enabled))
            ok = Refuse(SettingsTab.Affichage, rows, "", $"Au moins une diapositive doit être affichée{deck}.");
        // Slides of machines no longer active keep their place for when they come back.
        var listed = slides.Select(s => s.Key).ToHashSet();
        slides.AddRange(saved.Where(s => !listed.Contains(s.Key)));
        return ok ? slides : null;
    }

    private bool ParseDisplay()
    {
        var ok = true;
        if (SlideDurationSeconds is < 1 or > 3600)
            ok = Refuse(SettingsTab.Affichage, this, nameof(SlideDurationSeconds), "Durée d'affichage par défaut invalide (1 à 3600 s).");
        if (Station != null && DataRefreshMinutes is < 1 or > 60)
            ok = Refuse(SettingsTab.Affichage, this, nameof(DataRefreshMinutes), "Fréquence d'actualisation invalide (1 à 60 min).");
        return ok;
    }

    private List<NominalRateEntry>? ParseRates()
    {
        var (entries, ok) = (new List<NominalRateEntry>(), true);
        foreach (var row in Rates)
        {
            if (row.Weight.Trim().Length == 0 && row.Rate.Trim().Length == 0 && row.Tare.Trim().Length == 0)
                continue;
            var machine = row.MachineId;
            var where = machine.Length == 0 ? "" : $" ({machine})";
            bool Wrong(string field, string problem) => ok = Refuse(SettingsTab.Cadences, row, field, problem);

            var weightRead = TryParse(row.Weight, out var weight) && weight > 0;
            if (!weightRead)
                Wrong(nameof(row.Weight), $"Poids invalide{where} : « {row.Weight} » (nombre de grammes attendu).");
            else if (entries.Any(e => e.MachineId == machine && e.WeightGrams == weight))
                Wrong(nameof(row.Weight), $"Le poids {row.Weight} g apparaît deux fois pour {(machine.Length == 0 ? "Toutes" : machine)}.");
            if (!TryParse(row.Rate, out var rate))
                Wrong(nameof(row.Rate), $"Cadence invalide pour {row.Weight} g{where} : « {row.Rate} ».");
            if (!TryParse(row.Tare, out var tare) || weightRead && tare >= weight)
                Wrong(nameof(row.Tare), $"Poids du sachet vide invalide pour {row.Weight} g{where} : « {row.Tare} ».");
            entries.Add(new NominalRateEntry { MachineId = machine, WeightGrams = weight, RatePerMinute = rate, TareGrams = tare });
        }
        return ok ? entries.OrderBy(e => e.MachineId).ThenBy(e => e.WeightGrams).ToList() : null;
    }

    private List<PlannedBreak>? ParseBreaks()
    {
        var (breaks, ok) = (new List<PlannedBreak>(), true);
        foreach (var row in Breaks)
        {
            if (row.Start.Trim().Length == 0 && row.Duration.Trim().Length == 0)
                continue;
            if (!TryParseTime(row.Start, out var start))
                ok = Refuse(SettingsTab.Pauses, row, nameof(row.Start), $"Heure de pause invalide : « {row.Start} » (format 10:00 attendu).");
            if (!int.TryParse(row.Duration.Trim(), out var minutes) || minutes <= 0 || minutes > 480)
                ok = Refuse(SettingsTab.Pauses, row, nameof(row.Duration), $"Durée invalide pour la pause de {row.Start} : « {row.Duration} » (1 à 480 min).");
            breaks.Add(new PlannedBreak { Start = start, DurationMinutes = minutes });
        }
        return ok ? breaks.OrderBy(b => b.Start).ToList() : null;
    }

    private int? ParseStopThreshold()
    {
        if (int.TryParse(StopThreshold.Trim(), out var minutes) && minutes is >= 1 and <= 240)
            return minutes;
        Refuse(SettingsTab.Pauses, this, nameof(StopThreshold), $"Seuil d'arrêt invalide : « {StopThreshold} » (1 à 240 min).");
        return null;
    }

    private ColorThresholds? ParseColors()
    {
        var c = Colors;
        var ok = true;
        double? Read(string text, string what, double max, string field)
        {
            if (text.Trim().Length > 0 && TryParse(text, out var value) && value <= max)
                return value;
            ok = Refuse(SettingsTab.Couleurs, c, field, $"{what} invalide : « {text} » (nombre de 0 à {max:0} attendu).");
            return null;
        }
        var trsWarning = Read(c.TrsWarning, "TRS : seuil orange", 100, nameof(c.TrsWarning));
        var availabilityGood = Read(c.AvailabilityGood, "Disponibilité : seuil vert", 100, nameof(c.AvailabilityGood));
        var availabilityWarning = Read(c.AvailabilityWarning, "Disponibilité : seuil orange", 100, nameof(c.AvailabilityWarning));
        var performanceGood = Read(c.PerformanceGood, "Performance : seuil vert", 200, nameof(c.PerformanceGood));
        var performanceWarning = Read(c.PerformanceWarning, "Performance : seuil orange", 200, nameof(c.PerformanceWarning));
        var performanceHigh = Read(c.PerformanceHigh, "Performance : seuil haut", 200, nameof(c.PerformanceHigh));
        var qualityGood = Read(c.QualityGood, "Conformité : seuil vert", 100, nameof(c.QualityGood));
        var qualityWarning = Read(c.QualityWarning, "Conformité : seuil orange", 100, nameof(c.QualityWarning));
        // An unreadable value (null) is already refused, and compares to nothing.
        if (availabilityWarning > availabilityGood)
            ok = Refuse(SettingsTab.Couleurs, c, nameof(c.AvailabilityWarning), "Disponibilité : le seuil orange doit être inférieur ou égal au seuil vert.");
        if (performanceWarning > performanceGood)
            ok = Refuse(SettingsTab.Couleurs, c, nameof(c.PerformanceWarning), "Performance : le seuil orange doit être inférieur ou égal au seuil vert.");
        if (performanceGood > performanceHigh)
            ok = Refuse(SettingsTab.Couleurs, c, nameof(c.PerformanceHigh), "Performance : le seuil haut doit être supérieur ou égal au seuil vert.");
        if (qualityWarning > qualityGood)
            ok = Refuse(SettingsTab.Couleurs, c, nameof(c.QualityWarning), "Conformité : le seuil orange doit être inférieur ou égal au seuil vert.");
        if (!ok)
            return null;
        return new ColorThresholds
        {
            TrsWarningPercentOfTarget = trsWarning!.Value,
            AvailabilityGood = availabilityGood!.Value,
            AvailabilityWarning = availabilityWarning!.Value,
            PerformanceGood = performanceGood!.Value,
            PerformanceWarning = performanceWarning!.Value,
            PerformanceHigh = performanceHigh!.Value,
            QualityGood = qualityGood!.Value,
            QualityWarning = qualityWarning!.Value,
            // Set per machine (Machines tab): the fallback stays as is.
            WeightOverGood = _opened.Settings.Colors!.WeightOverGood,
            WeightOverWarning = _opened.Settings.Colors!.WeightOverWarning,
            WeightUnderWarning = _opened.Settings.Colors!.WeightUnderWarning,
            WeightUnderBad = _opened.Settings.Colors!.WeightUnderBad,
        };
    }

    private StopTickerSettings? ParseTicker()
    {
        var (t, ok) = (Ticker, true);
        if (!int.TryParse(t.Speed.Trim(), out var speed) || speed < StopTickerSettings.MinSpeed || speed > StopTickerSettings.MaxSpeed)
            ok = Refuse(SettingsTab.Couleurs, t, nameof(t.Speed),
                $"Vitesse invalide : « {t.Speed} » ({StopTickerSettings.MinSpeed} à {StopTickerSettings.MaxSpeed} pixels par seconde).");
        string ReadColor(string text, string what, string field)
        {
            if (CssColor(text) == null)
                ok = Refuse(SettingsTab.Couleurs, t, field, $"Couleur « {what} » invalide : « {text} » (ex. #E74C3C ou Red).");
            return text.Trim();
        }
        var read = new StopTickerSettings
        {
            SpeedPixelsPerSecond = speed,
            PanneColor = ReadColor(t.Panne, "Panne / sans cause", nameof(t.Panne)),
            OtherColor = ReadColor(t.Other, "Autre cause", nameof(t.Other)),
            PlannedColor = ReadColor(t.Planned, "Arrêt planifié / maintenance", nameof(t.Planned)),
            TextColor = ReadColor(t.Text, "Texte", nameof(t.Text)),
        };
        return ok ? read : null;
    }

    // Marks a field, and its tab with the first text. A field keeps the first
    // thing said about it. Always false, for the callers.
    private bool Refuse(SettingsTab tab, object row, string field, string message)
    {
        Problems.TryAdd(tab, message);
        FieldErrors.TryAdd((row, field), (tab, message));
        return false;
    }

    // ---- formats ----

    public static string Format(double value) => value.ToString("0.##", French);

    // "12,5", "12.5"; blank = 0. Never negative.
    public static bool TryParse(string text, out double value)
    {
        var normalized = text.Trim().Replace(',', '.');
        if (normalized.Length == 0)
        {
            value = 0;
            return true;
        }
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    public static string FormatTime(TimeSpan time) => time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    // "10:00", "9:30", "10h", "10h30".
    public static bool TryParseTime(string text, out TimeSpan start)
    {
        var normalized = text.Trim().ToLowerInvariant().Replace('h', ':');
        if (normalized.EndsWith(':'))
            normalized += "00";
        return TimeSpan.TryParseExact(normalized, new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out start)
               && start < TimeSpan.FromDays(1);
    }

    // A colour as the dashboard reads it ("#RRGGBB", "#AARRGGBB", or a colour
    // name: Red, Orange…), as CSS for the preview; null if not understood.
    public static string? CssColor(string text)
    {
        var t = text.Trim();
        if (t.StartsWith('#'))
        {
            var hex = t[1..];
            if (!hex.All(Uri.IsHexDigit))
                return null;
            return hex.Length switch
            {
                3 or 6 => t,
                // WPF: alpha first; CSS: alpha last.
                8 => "#" + hex[2..] + hex[..2],
                _ => null,
            };
        }
        var named = System.Drawing.Color.FromName(t);
        return t.Length > 0 && named.IsKnownColor && !named.IsSystemColor ? $"#{named.R:X2}{named.G:X2}{named.B:X2}" : null;
    }
}

// How a save went. Conflict: nothing was saved, someone else saved first.
public sealed record StationSave(bool Ok, string Message, SettingsConflict? Conflict = null);

public sealed record SettingsConflict(SharedCopy Latest, IReadOnlyList<SharedChange> Theirs, IReadOnlyList<SharedChange> Mine)
{
    // Changed by both, to something else.
    public IReadOnlyList<SharedChange> Both => Mine.Where(m => Theirs.Any(t => t.Key == m.Key && t.After != m.After)).ToList();
    public string Who => Latest.UpdatedBy.Length > 0 ? Latest.UpdatedBy : "Quelqu'un d'autre";
}

// A team renamed: what follows it, and what already has the new name (an
// earlier name found again): the two will be one.
public sealed record RenamePreview(TeamRename Rename, IReadOnlyList<TeamUse> Moves, IReadOnlyList<TeamUse> AlreadyThere)
{
    public static string List(IEnumerable<TeamUse> uses)
        => string.Join(", ", uses.Select(u => $"{u.Count.ToString("#,##0", StationSettingsEditor.French)} {(u.Count > 1 ? u.Plural : u.Singular)}")) is { Length: > 0 } text ? text : "rien";
}

// Tabs of Paramètres, in order.
public enum SettingsTab { Connexion, Machines, Lignes, Affichage, Cadences, Pauses, Equipes, Couleurs }

public sealed class MachineSettingsRow
{
    public string MachineId { get; init; } = "";
    public string OriginalName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sector { get; init; } = "";
    public bool Visible { get; set; } = true;
    public string TrsTarget { get; set; } = "";
    public string TrsTolerance { get; set; } = "";
    public string OverGood { get; set; } = "";
    public string OverWarning { get; set; } = "";
    public string UnderWarning { get; set; } = "";
    public string UnderBad { get; set; } = "";

    // A blank name is not saved (the old one stays): shown meanwhile.
    public string Label => Name.Trim() is { Length: > 0 } name ? name : OriginalName;
}

public sealed class RateRow
{
    public string MachineId { get; set; } = "";
    public string Weight { get; set; } = "";
    public string Rate { get; set; } = "";
    public string Tare { get; set; } = "";
}

public sealed class BreakRow
{
    public string Start { get; set; } = "";
    public string Duration { get; set; } = "";
}

// One day of the rotation cycle: the team index (or -1 = Repos) on each poste.
public sealed class RosterDay
{
    public int CycleDay { get; init; }
    public int Matin { get; set; } = -1;
    public int Soir { get; set; } = -1;
    public int Nuit { get; set; } = -1;
}

public sealed class SlideRow
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Enabled { get; set; } = true;
    public string Duration { get; set; } = "";
}

public sealed class ColorFields
{
    public string TrsWarning { get; set; } = "";
    public string AvailabilityGood { get; set; } = "";
    public string AvailabilityWarning { get; set; } = "";
    public string PerformanceGood { get; set; } = "";
    public string PerformanceWarning { get; set; } = "";
    public string PerformanceHigh { get; set; } = "";
    public string QualityGood { get; set; } = "";
    public string QualityWarning { get; set; } = "";
}

public sealed class TickerFields
{
    public string Speed { get; set; } = "";
    public string Panne { get; set; } = "";
    public string Other { get; set; } = "";
    public string Planned { get; set; } = "";
    public string Text { get; set; } = "";
}

// The desktop application's own part of Paramètres (IDesktopBridge.Station).
public interface IStationHost
{
    // Production and application databases tested / switched to what the
    // editor's settings now say (Provider, SqlServer).
    Task<(bool Success, string Message)> TestAsync(DatabaseProvider provider, SqlServerSettings sql);
    Task SwitchAsync();

    // The slide document: picked with the Windows file dialog; its state.
    Task<string?> BrowsePdfAsync();
    string PdfStatus(string path);

    void OpenConsole();

    // Saved: the dashboard and the TV screen reload with the new settings.
    void Applied();
}
