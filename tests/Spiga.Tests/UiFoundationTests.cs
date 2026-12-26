using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Spiga.Core;
using Spiga.Core.Security;
using Spiga.UI.Components;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// What every screen is built on (docs/ui-foundation.md): messages, unsaved
// changes, the inactivity lock, SpigaPage.Run, the shared wording and
// formats, the scale of the charts.
public class UiFoundationTests
{
    private const string Nbsp = "\u00A0";

    private sealed class MemoryStore : ISessionStore
    {
        public (int UserId, DateTime LastActivity)? Session;
        public Task SaveAsync(int userId, DateTime lastActivity) { Session = (userId, lastActivity); return Task.CompletedTask; }
        public Task<(int UserId, DateTime LastActivity)?> LoadAsync() => Task.FromResult(Session);
        public Task ClearAsync() { Session = null; return Task.CompletedTask; }
        public Task SaveModeAsync(SpigaMode? mode) => Task.CompletedTask;
        public Task<SpigaMode?> LoadModeAsync() => Task.FromResult<SpigaMode?>(null);
        public bool CanRememberDevice => false;
        public Task RememberDeviceAsync(int userId, string stamp) => Task.CompletedTask;
        public Task<(int UserId, string Stamp)?> LoadDeviceAsync() => Task.FromResult<(int, string)?>(null);
        public Task ForgetDeviceAsync() => Task.CompletedTask;
    }

    // ---------- Messages ----------

    [Fact]
    public void A_message_stays_when_the_page_reads_again_and_the_same_one_does_not_pile_up()
    {
        var feedback = new Feedback();
        feedback.Success("Enregistré.");
        feedback.Fail("La base ne répond pas.");
        feedback.Fail("La base ne répond pas.");
        Assert.Equal(new[] { "Enregistré.", "La base ne répond pas." }, feedback.Toasts.Select(t => t.Text));

        for (var i = 0; i < 10; i++)
            feedback.Success($"Ligne {i}");
        Assert.Equal(4, feedback.Toasts.Count);
        Assert.Equal("Ligne 9", feedback.Toasts[^1].Text);

        feedback.Dismiss(feedback.Toasts[0].Id);
        Assert.Equal(3, feedback.Toasts.Count);
    }

    [Fact]
    public void A_message_stays_long_enough_to_be_read()
    {
        Assert.Equal(6, Feedback.LifeOf(ToastKind.Success, "Enregistré.", false).TotalSeconds);
        Assert.Equal(10, Feedback.LifeOf(ToastKind.Success, "Supprimé.", true).TotalSeconds);
        Assert.Equal(12, Feedback.LifeOf(ToastKind.Error, "Non.", false).TotalSeconds);
        Assert.Equal(15, Feedback.LifeOf(ToastKind.Success, new string('a', 900), false).TotalSeconds);
    }

    [Fact]
    public async Task A_question_is_answered_once_and_signing_out_answers_no()
    {
        var feedback = new Feedback();
        var question = new Question("Supprimer le rôle « Chef » ?", "Il est donné à 4 comptes.", "Supprimer", "Annuler", true);
        var first = feedback.AskAsync(question);
        var second = feedback.AskAsync(question);
        Assert.False(await first);
        feedback.Answer(true);
        Assert.True(await second);
        Assert.Null(feedback.Asked);

        var third = feedback.AskAsync(question);
        feedback.Success("Enregistré.");
        feedback.Clear();
        Assert.False(await third);
        Assert.Empty(feedback.Toasts);
    }

    [Fact]
    public async Task Unsaved_changes_ask_before_leaving_and_only_then()
    {
        var feedback = new Feedback();
        var unsaved = new UnsavedChanges(feedback);
        object page = new(), dialog = new();
        Assert.True(await unsaved.ConfirmLeaveAsync());

        unsaved.Set(page, true);
        unsaved.Set(dialog, true);
        unsaved.Set(dialog, false);
        Assert.True(unsaved.Active);

        var stay = unsaved.ConfirmLeaveAsync();
        Assert.Equal("Modifications non enregistrées", feedback.Asked!.Title);
        feedback.Answer(false);
        Assert.False(await stay);
        Assert.True(unsaved.Has(page));

        var leave = unsaved.ConfirmLeaveAsync();
        feedback.Answer(true);
        Assert.True(await leave);
        Assert.False(unsaved.Active);
    }

    // ---------- SpigaPage.Run ----------

    private sealed class Page : SpigaPage
    {
        public Page(UserSession session, Feedback feedback, TimeProvider clock)
        {
            Session = session;
            Feedback = feedback;
            Clock = clock;
            Unsaved = new UnsavedChanges(feedback);
        }

        public Task<bool> Do(Func<Task> action, string? success = null) => Run(action, success);
        public Task<bool> Read(Func<Task> action) => Load(action);
        public Task<bool> Quiet(Func<Task> action) => Refresh(action);
        public string? Shown => Error;
        public int Drawn { get; private set; }
        protected override void Redraw() => Drawn++;
    }

    private static async Task<(TestApp App, UserSession Session, Feedback Feedback, Page Page, MemoryStore Store)> OpenAsync()
    {
        var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var store = new MemoryStore();
        var session = new UserSession(app.Auth, app.Clock, store);
        await session.SignInAsync(admin);
        var feedback = new Feedback();
        return (app, session, feedback, new Page(session, feedback, app.Clock), store);
    }

    [Fact]
    public async Task A_database_that_does_not_answer_is_a_message_with_a_retry_not_a_dead_page()
    {
        var (app, session, feedback, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        Func<Task> read = () => throw new SqliteException("injoignable", 14);
        Assert.False(await page.Read(read));
        Assert.Contains("La base de données ne répond pas.", page.Shown);
        Assert.NotNull(feedback.Failure);
        Assert.True(feedback.Failure!.Alone());
        Assert.Equal(ToastKind.Error, feedback.Toasts.Single().Kind);

        // A write says that nothing was saved and offers no second write.
        feedback.Clear();
        Assert.False(await page.Do(() => throw new SqliteException("injoignable", 14), "Enregistré."));
        Assert.Contains("Rien n'a été enregistré", page.Shown);
        // The words of the database are for the log.
        Assert.DoesNotContain("injoignable", page.Shown);
        Assert.DoesNotContain("SQLite", page.Shown);
        Assert.Null(feedback.Failure);
        Assert.DoesNotContain(feedback.Toasts, t => t.Kind == ToastKind.Success);
    }

    // Vue d'ensemble read its new figures every minute and never showed them.
    [Fact]
    public async Task A_quiet_refresh_draws_the_page_again_only_when_it_was_read()
    {
        var (app, session, _, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        Assert.True(await page.Quiet(() => Task.CompletedTask));
        Assert.Equal(1, page.Drawn);
        Assert.False(await page.Quiet(() => throw new SqliteException("no such table: produzione", 1)));
        Assert.Equal(1, page.Drawn);
    }

    [Fact]
    public async Task A_failed_read_is_said_once_in_the_page_that_has_a_place_for_it()
    {
        var (app, session, feedback, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        feedback.AddPlace();
        Assert.False(await page.Read(() => throw new SqliteException("no such table: produzione", 1)));
        Assert.NotNull(page.Shown);
        Assert.NotNull(feedback.Failure);
        Assert.Empty(feedback.Toasts);
        // A refused write has no place in the page: it is a message.
        Assert.False(await page.Do(() => throw new SqliteException("disk I/O error", 10), "Enregistré."));
        Assert.Single(feedback.Toasts);
    }

    [Fact]
    public void A_success_removes_the_errors_of_the_tries_before_not_those_of_the_same_click()
    {
        var feedback = new Feedback();
        feedback.BeginOperation();
        feedback.Fail("Date fermée.");
        feedback.BeginOperation();
        feedback.Fail("n°5 refusée");
        feedback.Success("3 saisies validées.");
        Assert.Equal(new[] { "n°5 refusée", "3 saisies validées." }, feedback.Toasts.Select(t => t.Text));
    }

    [Fact]
    public void A_failure_on_screen_keeps_the_rules_words_and_hides_those_of_the_system()
    {
        Assert.Equal("Choix non enregistré : Réservé à l'administrateur.",
            PlainError.Of(new RuleViolationException("Réservé à l'administrateur."), "Choix non enregistré"));
        Assert.Equal("Export impossible. " + PlainError.Log,
            PlainError.Of(new UnauthorizedAccessException("Access to the path '/srv/spiga/x.pdf' is denied."), "Export impossible"));
        var down = PlainError.Of(new InvalidOperationException("x", new SqliteException("no such table: produzione", 1)), "Pointages illisibles");
        Assert.Equal("Pointages illisibles : la base de données ne répond pas. Réessayez dans un instant.", down);
    }

    // ---------- figures ----------

    [Fact]
    public void Masses_side_by_side_share_the_unit_of_the_largest()
    {
        Assert.Equal(new[] { "20,9 t", "20,3 t", "41,1 t" }, new[] { 20865.0, 20257, 41122 }.Select(kg => Fmt.MassAs(kg, 41122).Replace('\u00a0', ' ')));
        Assert.Equal("0,045 t", Fmt.MassAs(45, 41122).Replace('\u00a0', ' '));
        Assert.Equal(Fmt.Kg(269), Fmt.MassAs(269, 392));
    }

    [Fact]
    public void After_the_poste_the_card_names_the_last_product_made_or_nothing()
    {
        var at = new DateTime(2026, 12, 23, 6, 0, 0);
        var lots = new[]
        {
            new ProductionBucket { MachineId = "CC01", StartTime = at.AddHours(3), ProductName = "Couscous fin" },
            new ProductionBucket { MachineId = "CC01", StartTime = at, ProductName = "Couscous moyen" },
            new ProductionBucket { MachineId = "CC02", StartTime = at.AddHours(5), ProductName = "Couscous gros" },
        };
        Assert.Equal("Couscous fin", MachineLive.ProductOf("CC01", null, lots));
        Assert.Equal("Orge", MachineLive.ProductOf("CC01", new MachineState(true, true, at, "Orge"), lots));
        Assert.Null(MachineLive.ProductOf("CC03", null, lots));
    }

    [Fact]
    public async Task The_failure_goes_away_when_the_same_read_works_again()
    {
        var (app, session, feedback, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        var down = true;
        Task Read() => down ? throw new TimeoutException() : Task.CompletedTask;
        Assert.False(await page.Read(Read));
        Assert.NotNull(feedback.Failure);
        // Another operation of the page that works says nothing about the read.
        Assert.True(await page.Do(() => Task.CompletedTask, "Noté."));
        Assert.NotNull(feedback.Failure);
        down = false;
        Assert.True(await page.Read(Read));
        Assert.Null(feedback.Failure);
    }

    [Fact]
    public async Task A_refusal_is_a_message_a_cancelled_read_is_the_callers_business()
    {
        var (app, session, feedback, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        Assert.False(await page.Do(() => throw new RuleViolationException("Date fermée."), "Enregistré."));
        Assert.Equal("Date fermée.", page.Shown);
        Assert.Null(feedback.Failure);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => page.Do(() => throw new TaskCanceledException()));
        Assert.True(await page.Do(() => Task.CompletedTask, "Enregistré."));
        Assert.Null(page.Shown);
        Assert.Equal("Enregistré.", feedback.Toasts[^1].Text);
    }

    [Fact]
    public async Task A_refresh_that_fails_says_nothing()
    {
        var (app, session, feedback, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        Assert.False(await page.Quiet(() => throw new TimeoutException()));
        Assert.Empty(feedback.Toasts);
        Assert.Null(feedback.Failure);
        Assert.True(await page.Quiet(() => Task.CompletedTask));
    }

    [Fact]
    public async Task Signed_out_nothing_runs_and_no_error_is_left_for_the_next_person()
    {
        var (app, session, feedback, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        // Signed out while the page was loading.
        Assert.False(await page.Do(async () =>
        {
            await session.SignOutAsync();
            throw new InvalidOperationException("plus d'acteur");
        }));
        Assert.Empty(feedback.Toasts);
        var ran = false;
        Assert.False(await page.Do(() => { ran = true; return Task.CompletedTask; }));
        Assert.False(ran);
    }

    [Fact]
    public async Task Behind_the_lock_nothing_is_read_or_written_until_the_password_is_given()
    {
        var (app, session, _, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        app.Clock.Now = app.Clock.Now.AddMinutes(20);
        session.CheckInactivity();
        Assert.True(session.IsLocked);

        var runs = 0;
        Task Count() { runs++; return Task.CompletedTask; }
        var waiting = page.Do(Count);
        Assert.False(await page.Do(Count));   // one waits, the others are dropped
        Assert.False(await page.Quiet(Count));
        Assert.False(waiting.IsCompleted);
        await ((IHandleEvent)page).HandleEventAsync(new EventCallbackWorkItem((Action)(() => runs++)), new EventArgs());
        Assert.Equal(0, runs);

        await session.UnlockAsync("faux");
        Assert.False(waiting.IsCompleted);
        Assert.Equal(LoginStatus.Success, (await session.UnlockAsync(TestApp.AdminPassword)).Status);
        Assert.True(await waiting);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Changing_user_at_the_lock_drops_what_was_waiting()
    {
        var (app, session, _, page, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        app.Clock.Now = app.Clock.Now.AddMinutes(20);
        session.CheckInactivity();
        var ran = false;
        var waiting = page.Do(() => { ran = true; return Task.CompletedTask; });
        await session.SignOutAsync();
        Assert.False(await waiting);
        Assert.False(ran);
    }

    // ---------- Inactivity lock ----------

    [Fact]
    public async Task The_user_is_warned_one_minute_before_the_lock_and_a_click_postpones_it()
    {
        var (app, session, _, _, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        var timeout = session.Policy.SessionTimeoutMinutes;
        app.Clock.Now = app.Clock.Now.AddMinutes(timeout).AddSeconds(-61);
        session.CheckInactivity();
        Assert.False(session.IsLockWarning);
        app.Clock.Now = app.Clock.Now.AddSeconds(2);
        session.CheckInactivity();
        Assert.True(session.IsLockWarning);
        Assert.False(session.IsLocked);
        session.Touch();
        Assert.False(session.IsLockWarning);
        Assert.Equal(timeout, session.TimeBeforeLock.TotalMinutes, 3);
    }

    // A PC that slept: the first click finds the time already over.
    [Fact]
    public async Task The_first_click_after_the_time_is_over_locks_instead_of_staying_signed_in()
    {
        var (app, session, _, _, _) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        app.Clock.Now = app.Clock.Now.AddHours(8);
        session.Touch();
        Assert.True(session.IsLocked);
        session.Touch();
        Assert.True(session.IsLocked);
    }

    [Fact]
    public async Task A_tab_reloaded_while_locked_asks_for_the_sign_in_again()
    {
        var (app, session, _, _, store) = await OpenAsync();
        using var _1 = app;
        using var _2 = session;
        app.Clock.Now = app.Clock.Now.AddMinutes(20);
        session.CheckInactivity();
        await session.EndStoredSessionAsync();
        // Even if the inactivity time is made longer meanwhile.
        await app.Admin.SavePolicyAsync(session.Actor!, new SecurityPolicy { SessionTimeoutMinutes = 480 });

        using var reloaded = new UserSession(app.Auth, app.Clock, store);
        Assert.False(await reloaded.TryResumeAsync());
        Assert.True(reloaded.ResumeRefused);
        Assert.Null(reloaded.Actor);
        Assert.Null(store.Session);
    }

    [Fact]
    public async Task Rights_changed_during_the_lock_build_the_screens_again()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        using var session = new UserSession(app.Auth, app.Clock, new MemoryStore());
        await session.SignInAsync(chef);

        async Task LockAndUnlock()
        {
            app.Clock.Now = app.Clock.Now.AddMinutes(20);
            session.CheckInactivity();
            Assert.True(session.IsLocked);
            Assert.Equal(LoginStatus.Success, (await session.UnlockAsync("Password2026x")).Status);
        }

        await LockAndUnlock();
        Assert.Equal(0, session.Generation);
        var role = await app.RoleAsync("chef-equipe");
        await app.Admin.UpdateRoleAsync(admin, role.Id, new RoleChange(role.Name, "", true, role.Permissions.With(Perm.DechetsValider, false), role.AssignableRoleIds));
        await LockAndUnlock();
        Assert.Equal(1, session.Generation);
    }

    // ---------- What one person leaves behind ----------

    // Every property of UiState, those added later included: Reset() must
    // put it back as it was at the start.
    [Fact]
    public void Signing_out_forgets_every_filter_and_choice_of_the_screens()
    {
        var state = new UiState();
        var fresh = new UiState();
        var properties = typeof(UiState).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var p in properties)
        {
            if (p.PropertyType == typeof(bool))
                p.SetValue(state, true);
            else if (p.PropertyType == typeof(string))
                p.SetValue(state, "x");
            else if (p.CanWrite)
                p.SetValue(state, Filled(Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType));
            else if (p.GetValue(state) is System.Collections.IDictionary d)
                d.Add("x", Filled(p.PropertyType.GetGenericArguments()[1]));
            else
                p.PropertyType.GetMethod("Add")!.Invoke(p.GetValue(state), new object[] { "x" });
        }
        state.Reset();
        foreach (var p in properties)
        {
            if (p.CanWrite)
                Assert.True(Equals(p.GetValue(fresh), p.GetValue(state)), p.Name + " n'est pas remis à zéro.");
            else
                Assert.True(!((System.Collections.IEnumerable)p.GetValue(state)!).Cast<object>().Any(), p.Name + " n'est pas vidé.");
        }

        static object Filled(Type type) => type == typeof(int) ? 1
            : type.IsValueType ? Activator.CreateInstance(type)!
            : System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
    }

    [Fact]
    public void Every_entry_of_the_menu_has_its_own_icon()
        => Assert.All(ModuleCatalog.Navigation, i => Assert.True(Icons.Has(i.Key), i.Key + " n'a pas d'icône."));

    // ---------- Shared wording ----------

    private static readonly DateTime Now = new(2026, 7, 27, 9, 0, 0);

    // The same four states on every screen; a slot of the Planification is
    // never a fault, even on a machine that is switched off.
    [Fact]
    public void A_machine_state_is_said_with_the_same_word_everywhere()
    {
        var running = new MachineState(true, true, Now, null);
        var stopped = new MachineState(true, false, Now, null);
        var silent = new MachineState(false, false, default(DateTime), null);
        var unqualified = new OngoingStop { Start = Now.AddMinutes(-12) };
        var slot = new OngoingStop { Start = Now.AddMinutes(-75), IsNoData = true, Slot = new MaintenanceEvent { Kind = SlotKind.PlannedStop, Task = "Nettoyage" } };

        Assert.Equal(MachineRunState.Running, MachineStatus.Of(running, null).State);
        Assert.Equal(MachineRunState.Stopped, MachineStatus.Of(stopped, null).State);
        Assert.Equal(MachineRunState.NoData, MachineStatus.Of(silent, null).State);
        Assert.Equal(MachineRunState.NoData, MachineStatus.Of(null, null).State);
        Assert.Null(MachineStatus.Of(silent, null).LastData);
        var stop = MachineStatus.Of(stopped, unqualified);
        Assert.Equal("cause à définir · depuis 12 min", stop.Detail(Now));
        var planned = MachineStatus.Of(silent, slot);
        Assert.Equal(("Arrêt planifié", "warn"), (planned.Label, planned.Css));
        Assert.EndsWith("depuis 1 h 15", planned.Detail(Now));
        Assert.Equal("1 en marche · 1 à l'arrêt · 1 arrêt planifié · 1 sans données",
            MachineStatus.Summary(new[] { MachineStatus.Of(running, null), stop, planned, MachineStatus.Of(silent, null) }));
        Assert.Equal("0 en marche", MachineStatus.Summary(Array.Empty<MachineStatus>()));
    }

    [Fact]
    public void How_old_the_data_is_says_when_it_stopped()
    {
        Assert.Equal("Dernière donnée à 08:58", DataAgeText.Text(Now.AddMinutes(-2), Now));
        // Orange with the machines « Sans données » (3 min), red at 10 min.
        Assert.Equal(SpigaDashboards.App.Data.ProductionRepository.SilentAfter, DataAgeText.LateAfter);
        Assert.Equal(DataFreshness.Fresh, DataAgeText.Of(Now.AddSeconds(-179), Now));
        Assert.Equal(DataFreshness.Late, DataAgeText.Of(Now.AddMinutes(-3), Now));
        Assert.Equal("Dernière donnée à 08:51", DataAgeText.Text(Now.AddMinutes(-9), Now));
        Assert.Equal("Données arrêtées à 08:50", DataAgeText.Text(Now.AddMinutes(-10), Now));
        Assert.Equal("Données arrêtées à 07:00", DataAgeText.Text(Now.AddHours(-2), Now));
        Assert.Equal("Données arrêtées au 26/07 à 22:10", DataAgeText.Text(new DateTime(2026, 7, 26, 22, 10, 0), Now));
        Assert.Equal("Aucune donnée de production récente", DataAgeText.Text(default(DateTime), Now));
        Assert.Equal(DataFreshness.None, DataAgeText.Of(null, Now));
    }

    [Fact]
    public void Figures_keep_their_unit_on_the_same_line()
    {
        Assert.Equal($"78,4{Nbsp}%", Fmt.Pct(78.4));
        Assert.Equal($"62,5{Nbsp}%", Fmt.TargetPct(62.5));
        Assert.Equal($"45{Nbsp}%", Fmt.TargetPct(45));
        Assert.Equal($"0,015{Nbsp}%", Fmt.SharePct(0.015));
        Assert.Equal($"1,25{Nbsp}%", Fmt.SharePct(1.25));
        Assert.Equal($"0,00{Nbsp}%", Fmt.SharePct(0));
        Assert.Equal($"0,125{Nbsp}kg", Fmt.KgExact(0.125));
        Assert.Equal($"999{Nbsp}kg", Fmt.Mass(999));
        Assert.Equal($"1{Nbsp}200{Nbsp}kg", Fmt.Mass(1200));
        Assert.Equal("N/D", Fmt.Pct(null));
        Assert.Equal("—", Fmt.Date(default(DateTime)));
        Assert.Equal("jamais", Fmt.Ago(default(DateTime), Now));
        Assert.DoesNotContain(" %", Fmt.Factors(95, null, 100));
    }

    [Fact]
    public void The_month_before_and_the_typed_dates_stay_production_days()
    {
        var now = new DateTime(2026, 3, 1, 2, 0, 0); // still the day of 28 February
        Assert.Equal((new DateTime(2026, 1, 1), new DateTime(2026, 1, 31)), Period.Today(now).As(PeriodKind.LastMonth, now).Days(now));
        var later = new DateTime(2026, 3, 1, 7, 0, 0);
        Assert.Equal((new DateTime(2026, 2, 1), new DateTime(2026, 2, 28)), Period.Today(later).As(PeriodKind.LastMonth, later).Days(later));

        // « Dates » opens on the days shown; never after today; the other end follows.
        var custom = new Period(PeriodKind.Last7Days, default, default).As(PeriodKind.Custom, Now);
        Assert.Equal((new DateTime(2026, 7, 21), new DateTime(2026, 7, 27)), custom.Days(Now));
        Assert.Equal((new DateTime(2026, 7, 27), new DateTime(2026, 7, 27)), custom.WithFrom(new DateTime(2027, 1, 1), Now).Days(Now));
        Assert.Equal((new DateTime(2026, 7, 2), new DateTime(2026, 7, 2)), custom.WithTo(new DateTime(2026, 7, 2), Now).Days(Now));
        Assert.Equal((new DateTime(2026, 7, 1, 6, 0, 0), new DateTime(2026, 7, 4, 6, 0, 0)), Period.RangeOf(new DateTime(2026, 7, 1), new DateTime(2026, 7, 3)));
    }

    // ---------- Charts ----------

    [Theory]
    [InlineData(0.02)]
    [InlineData(0.000004)]
    [InlineData(0.7)]
    [InlineData(3)]
    [InlineData(97)]
    [InlineData(12345)]
    public void The_scale_follows_the_highest_value(double highest)
    {
        var (min, max, step) = ChartScale.Of(new[] { 0, highest / 2, highest }, null, null, false);
        Assert.Equal(0, min);
        Assert.True(max >= highest && max <= highest * 1.7, $"{max} pour {highest}");
        Assert.InRange(Math.Round((max - min) / step), 3, 8);
        // No two ticks with the same text, whatever the format of the chart.
        var ticks = ChartScale.Ticks(min, max, step, v => Fmt.Pct(v, 0));
        Assert.Equal(ticks.Count, ticks.Distinct().Count());
        Assert.All(ticks, t => Assert.EndsWith("%", t));
    }

    [Fact]
    public void A_count_has_whole_steps_and_an_empty_chart_has_a_scale()
    {
        Assert.Equal(1, ChartScale.Of(new double[] { 1, 2 }, null, null, true).Interval);
        var (min, max, step) = ChartScale.Of(Array.Empty<double>(), null, null, false);
        Assert.True(max > min && step > 0);
        Assert.Equal((0, 100, 25), ChartScale.Of(new double[] { 40 }, 0, 100, false));
    }

    [Fact]
    public void An_empty_value_is_last_in_both_directions()
    {
        var column = new GridColumn<int?>("Note", v => v?.ToString() ?? "—", v => v);
        var rows = new int?[] { 40, null, 90, 70 };
        Assert.Equal(new int?[] { 40, 70, 90, null }, GridColumn<int?>.Sort(rows, column, descending: false));
        Assert.Equal(new int?[] { 90, 70, 40, null }, GridColumn<int?>.Sort(rows, column, descending: true));
    }
}
