using Dapper;
using Microsoft.Data.Sqlite;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using Xunit;

namespace Spiga.Tests;

// Paramètres opened by several people: nobody erases anybody (ADM-01),
// everything is in the audit trail (ADM-08), another process follows (SH-04).
public sealed class SharedSettingsTests
{
    private static readonly ChangeAuthor Amel = new("amel", "Amel Ben Salah", "PC-1");
    private static readonly ChangeAuthor Slim = new("slim", "Slim Témoin", "PC-2");

    // The web site: one AppSettings and one sync for everyone, an editor each.
    internal sealed class Site
    {
        public Site(TestApp app, LiveDb live)
        {
            Sync = new SharedSettingsSync(new SharedSettingsRepository(app.AppData, live.Factory), Settings, new SettingsService());
            Repository = new ProductionRepository(live.Factory, app.AppData, Settings);
        }

        public AppSettings Settings { get; } = new();
        public SharedSettingsSync Sync { get; }
        public ProductionRepository Repository { get; }

        public async Task<StationSettingsEditor> OpenAsync()
        {
            var editor = new StationSettingsEditor(Settings, new SettingsService(), Sync, Repository, new NoDesktop());
            await editor.LoadAsync();
            return editor;
        }
    }

    private static MachineSettingsRow Row(StationSettingsEditor e, string id) => e.Machines.Single(m => m.MachineId == id);

    [Fact]
    public async Task The_second_of_two_editors_is_told_and_erases_nothing()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new Site(app, live);
        var (a, b) = (await site.OpenAsync(), await site.OpenAsync());

        Row(a, "PC01").TrsTarget = "71";
        Assert.True((await a.SaveAsync(Amel)).Ok);

        Row(b, "CC01").TrsTarget = "51";
        b.StopThreshold = "7";
        var refused = await b.SaveAsync(Slim);
        Assert.False(refused.Ok);
        var conflict = refused.Conflict!;
        Assert.Equal("Amel Ben Salah (amel)", conflict.Who);
        var theirs = Assert.Single(conflict.Theirs);
        Assert.Equal(("TRS cible · Peseuse PC01", "45 %", "71 %"), (theirs.Label, theirs.Before, theirs.After));
        Assert.Equal(2, conflict.Mine.Count);
        Assert.Empty(conflict.Both);
        // Nothing saved, nothing lost: what is typed is still in the form.
        Assert.Equal(71, site.Settings.TrsTarget("PC01"));
        Assert.Equal(45, site.Settings.TrsTarget("CC01"));
        Assert.Equal("51", Row(b, "CC01").TrsTarget);

        await b.ReapplyAsync(conflict);
        Assert.Equal(("71", "51", "7"), (Row(b, "PC01").TrsTarget, Row(b, "CC01").TrsTarget, b.StopThreshold));
        Assert.True((await b.SaveAsync(Slim)).Ok);
        Assert.Equal((71, 51, 7), (site.Settings.TrsTarget("PC01"), site.Settings.TrsTarget("CC01"), site.Settings.StopThresholdMinutes));
    }

    [Fact]
    public async Task Every_refused_field_is_marked_at_once_and_unmarked_once_corrected()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var e = await new Site(app, live).OpenAsync();
        Assert.Null(e.Validate());
        var (pc01, cc01) = (Row(e, "PC01"), Row(e, "CC01"));
        (pc01.TrsTarget, cc01.TrsTarget, cc01.OverGood) = ("abc", "150", "x");
        var (first, twin) = (new RateRow { Weight = "500", Rate = "vite", Tare = "600" }, new RateRow { Weight = "500", Rate = "60" });
        e.Rates.Clear();
        e.Rates.AddRange(new[] { first, twin });
        e.StopThreshold = "0";
        e.Colors.QualityWarning = "100";
        e.Colors.QualityGood = "90";
        e.TeamNames[1] = e.TeamNames[0];

        Assert.Equal(SettingsTab.Machines, e.Validate());
        Assert.Equal(3, e.ErrorsOf(SettingsTab.Machines).Count);
        Assert.Contains("abc", e.ErrorOf(pc01, nameof(pc01.TrsTarget)));
        Assert.Contains("150", e.ErrorOf(cc01, nameof(cc01.TrsTarget)));
        Assert.NotNull(e.ErrorOf(cc01, nameof(cc01.OverGood)));
        Assert.NotNull(e.ErrorOf(first, nameof(first.Rate)));
        Assert.NotNull(e.ErrorOf(first, nameof(first.Tare)));
        Assert.Contains("deux fois", e.ErrorOf(twin, nameof(twin.Weight)));
        Assert.Null(e.ErrorOf(first, nameof(first.Weight)));
        Assert.NotNull(e.ErrorOf(e, nameof(e.StopThreshold)));
        Assert.NotNull(e.ErrorOf(e.Colors, nameof(e.Colors.QualityWarning)));
        Assert.NotNull(e.ErrorOf(e.TeamNames, "1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.SaveAsync(Amel));

        pc01.TrsTarget = "45";
        e.Recheck();
        Assert.Null(e.ErrorOf(pc01, nameof(pc01.TrsTarget)));
        Assert.Equal(2, e.ErrorsOf(SettingsTab.Machines).Count);
    }

    // The save of the lines says the same as the marks.
    [Fact]
    public void Every_wrong_line_of_the_dashboard_is_named()
    {
        var rows = new[]
        {
            new LineRow { Name = "A", Sector = "conditionnement", Machines = "CC01, NOPE" },
            new LineRow { Name = "a", Sector = "", Machines = "CC01" },
        };
        var told = new List<(LineRow Row, string Field)>();
        var (lines, problem) = WebDeck.Parse(rows, new[] { "CC01" }, null, (row, field, _) => told.Add((row, field)));
        Assert.Null(lines);
        Assert.NotNull(problem);
        Assert.Contains((rows[0], nameof(LineRow.Machines)), told);
        Assert.Equal(new[] { nameof(LineRow.Name), nameof(LineRow.Sector), nameof(LineRow.Machines) }, told.Where(t => t.Row == rows[1]).Select(t => t.Field));
    }

    [Fact]
    public async Task The_same_value_changed_by_both_is_pointed_out()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new Site(app, live);
        var (a, b) = (await site.OpenAsync(), await site.OpenAsync());
        Row(a, "PC01").TrsTarget = "71";
        Row(a, "CC01").Name = "Tamis";
        await a.SaveAsync(Amel);
        Row(b, "PC01").TrsTarget = "60";
        Row(b, "CC01").Name = "Trieuse";
        var conflict = (await b.SaveAsync(Slim)).Conflict!;
        Assert.Equal(new[] { "nom:CC01", "trs:PC01" }, conflict.Both.Select(c => c.Key).Order());
        await b.ReapplyAsync(conflict);
        Assert.Equal(("60", "Trieuse", "Tamis"), (Row(b, "PC01").TrsTarget, Row(b, "CC01").Name, Row(b, "CC01").OriginalName));
        await b.LoadAsync();
        Assert.Equal(("71", "Tamis"), (Row(b, "PC01").TrsTarget, Row(b, "CC01").Name));
    }

    [Fact]
    public async Task Two_processes_are_checked_by_the_database()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var (one, two) = (new Site(app, live), new Site(app, live));
        var first = await one.OpenAsync();
        Row(first, "PC01").TrsTarget = "50";
        await first.SaveAsync(Amel);
        var (a, b) = (await one.OpenAsync(), await two.OpenAsync());
        Row(a, "PC01").TrsTarget = "71";
        Row(b, "PC01").TrsTarget = "72";
        var saves = await Task.WhenAll(Task.Run(() => a.SaveAsync(Amel)), Task.Run(() => b.SaveAsync(Slim)));
        Assert.Single(saves, s => s.Ok);
        Assert.Single(saves, s => s.Conflict != null);
    }

    private sealed class LockedFile : SettingsService
    {
        public override void Save(AppSettings settings) => throw new IOException("The process cannot access the file");
    }

    // The base accepted: said as saved, even when the PC's own copy cannot be written.
    [Fact]
    public async Task A_locked_local_copy_does_not_say_that_nothing_was_saved()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var settings = new AppSettings();
        var sync = new SharedSettingsSync(new SharedSettingsRepository(app.AppData, live.Factory), settings, new LockedFile());
        var (first, second) = (await sync.OpenAsync(), await sync.OpenAsync());
        SharedSettings With(int minutes)
        {
            var wanted = first.Settings.Clone();
            wanted.StopThresholdMinutes = minutes;
            return wanted;
        }
        Assert.Equal(SharedSaveOutcome.Saved, (await sync.SaveAsync(first, With(7), Amel)).Outcome);
        Assert.Equal(7, settings.StopThresholdMinutes);
        var late = await sync.SaveAsync(second, With(9), Slim);
        Assert.Equal((SharedSaveOutcome.Conflict, 7), (late.Outcome, late.Latest!.Settings.StopThresholdMinutes));
    }

    // Windows refuses a file that another one is writing: tried again.
    [Fact]
    public async Task Saves_of_the_local_copy_at_the_same_moment_all_succeed()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 5; i++)
                new SettingsService().Save(new AppSettings());
        })));
        Assert.True(File.Exists(Path.Combine(SettingsService.SettingsFolder, "settings.json")));
    }

    [Fact]
    public async Task Every_changed_value_is_audited_with_before_after_and_the_person()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var editor = await new Site(app, live).OpenAsync();
        Row(editor, "CC01").TrsTarget = "62,5";
        editor.Breaks[0].Duration = "25";
        editor.Colors.QualityGood = "97";
        Assert.True((await editor.SaveAsync(Amel)).Ok);
        // Nothing changed: nothing written.
        Assert.True((await editor.SaveAsync(Amel)).Ok);

        var rows = (await app.AuditAsync()).Where(e => e.Action == Core.Audit.AuditActions.SettingChanged).ToList();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(("amel", "PC-1", Modules.Parametres), (r.UserLogin, r.Workstation, r.Module)));
        var trs = rows.Single(r => r.Target.StartsWith("TRS"));
        Assert.Equal(("TRS cible · CC01", "45 %", "62,5 %"), (trs.Target, trs.OldValue, trs.NewValue));
        Assert.Contains(rows, r => (r.OldValue, r.NewValue) == ("20 min", "25 min"));
    }

    // Values the form does not show as they are (rounded, or of a machine not
    // listed) are left alone.
    [Fact]
    public async Task Only_what_was_typed_is_saved()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var site = new Site(app, live);
        site.Settings.NominalRates[0].TareGrams = 4.123;
        var editor = await site.OpenAsync();
        editor.StopThreshold = "9";
        Assert.Single(editor.Changes());
        await editor.SaveAsync(Amel);
        Assert.Equal(4.123, site.Settings.NominalRates.Single(r => r.MachineId == "CC01" && r.WeightGrams == 800).TareGrams);
        Assert.True(site.Settings.MachineTrsTargets.ContainsKey("RIC2"));
        Assert.False(editor.HasChanges);
    }

    // The WPF Paramètres window: opened, then the site saves and this PC's
    // refresh receives it: saving must not put the old values back.
    [Fact]
    public async Task The_desktop_window_does_not_erase_a_save_received_while_it_was_open()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var (web, desktop) = (new Site(app, live), new Site(app, live));
        var first = await web.OpenAsync();
        first.StopThreshold = "6";
        await first.SaveAsync(Amel);
        await desktop.Sync.PullAsync();
        var snapshot = SharedSettings.Serialize(desktop.Settings);

        var other = await web.OpenAsync();
        Row(other, "PC01").TrsTarget = "71";
        await other.SaveAsync(Amel);
        await desktop.Sync.PullAsync();
        desktop.Settings.MachineTrsTargets = new() { ["PC01"] = 45, ["CC01"] = 50 };
        var refused = await desktop.Sync.PushAsync(snapshot);
        Assert.Equal(SharedSaveOutcome.Conflict, refused.Outcome);
        Assert.Contains("Amel", refused.Message);
        Assert.Equal(71, desktop.Settings.TrsTarget("PC01"));
        // As the message says, saving again replaces.
        desktop.Settings.StopThresholdMinutes = 8;
        Assert.Equal(SharedSaveOutcome.Saved, (await desktop.Sync.PushAsync(snapshot)).Outcome);
    }

    [Fact]
    public async Task Names_empty_or_given_twice_are_refused()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var editor = await new Site(app, live).OpenAsync();
        void Refused(SettingsTab tab, string text)
        {
            Assert.Equal(tab, editor.Validate());
            Assert.Contains(text, editor.Problems[tab]);
        }
        Row(editor, "CC01").Name = "peseuse pc01";
        Refused(SettingsTab.Machines, "même nom");
        Row(editor, "CC01").Name = " ";
        Refused(SettingsTab.Machines, "Donnez un nom");
        Row(editor, "CC01").Name = "Contrôle CC01";
        editor.TeamNames[0] = "";
        Refused(SettingsTab.Equipes, "Donnez un nom à l'équipe 1");
        editor.TeamNames[0] = "Équipe E";
        editor.TeamNames[1] = "equipe e";
        Refused(SettingsTab.Equipes, "Deux équipes");
        // Names swapped: not a rename.
        (editor.TeamNames[0], editor.TeamNames[1]) = ("Equipe B", "Equipe D");
        Refused(SettingsTab.Equipes, "échanger");
        (editor.TeamNames[0], editor.TeamNames[1]) = ("Equipe D", "Equipe B");
        Assert.Null(editor.Validate());
    }

    // SH-04: another process saved; nobody here opened Paramètres.
    [Fact]
    public async Task What_another_process_saves_is_followed()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var (here, there) = (new Site(app, live), new Site(app, live));
        var plant = new PlantData(here.Repository, here.Settings, new TeamScheduleService(here.Settings), app.Clock);
        var watch = new SharedSettingsWatch(here.Sync, here.Settings, here.Repository, plant);
        await watch.CheckAsync();
        await plant.GetMachinesAsync();
        Assert.False(await watch.CheckAsync());

        var editor = await there.OpenAsync();
        Row(editor, "CC01").TrsTarget = "95";
        await editor.SaveAsync(Slim);
        Assert.Equal(45, here.Settings.TrsTarget("CC01"));
        Assert.True(await watch.CheckAsync());
        Assert.Equal(95, here.Settings.TrsTarget("CC01"));

        // A name alone: no new version of the settings.
        Row(editor, "CC01").Name = "Tamis";
        await editor.SaveAsync(Slim);
        Assert.Equal("Contrôle CC01", plant.NameOf("CC01"));
        Assert.True(await watch.CheckAsync());
        await plant.GetMachinesAsync();
        Assert.Equal("Tamis", plant.NameOf("CC01"));
        Assert.False(await watch.CheckAsync());
    }

    [Fact]
    public async Task A_target_for_a_sector_and_a_machine_added_to_a_line()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var editor = await new Site(app, live).OpenAsync();
        var sector = Row(editor, "CC01").Sector;
        editor.SetTargets(sector, "62,5");
        Assert.All(editor.Machines, m => Assert.Equal(m.Sector == sector, m.TrsTarget == "62,5"));
        editor.Lines.Clear();
        editor.AddLine();
        editor.AddToLine(editor.Lines[0], "CC01");
        editor.AddToLine(editor.Lines[0], "PC01");
        Assert.Equal("CC01, PC01", editor.Lines[0].Machines);
        Assert.DoesNotContain(editor.FreeMachines, m => m.MachineId is "CC01" or "PC01");
    }
}
