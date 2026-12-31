using System.Data.Common;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Components;

// Base of every screen: the signed-in actor, the clock, and Run(), which
// turns a refused operation or a database failure into a message instead of
// an error page. How to use each piece: docs/ui-foundation.md.
public abstract class SpigaPage : ComponentBase, IHandleEvent
{
    [Inject] protected UserSession Session { get; set; } = default!;
    [Inject] protected TimeProvider Clock { get; set; } = default!;
    [Inject] protected NavigationManager Nav { get; set; } = default!;
    [Inject] protected Feedback Feedback { get; set; } = default!;
    [Inject] protected UnsavedChanges Unsaved { get; set; } = default!;

    private string? _error, _info;
    // Someone clicked or typed on this page: it is no longer rebuilt by
    // itself after a failure.
    private bool _touched;
    private bool _waitingForUnlock;

    protected Actor Actor => Session.Actor!;
    protected bool CanEditStationSettings => Session.Can(Perm.ParametresPoste);
    protected DateTime Now => Clock.GetLocalNow().DateTime;

    // Shown over the page, wherever it is scrolled, and by <Flash> at its
    // place in the page until the next operation.
    protected string? Error
    {
        get => _error;
        set
        {
            _error = value;
            if (!string.IsNullOrEmpty(value))
                Feedback.Fail(value);
        }
    }

    // Shown over the page; it stays there when the page reads its data again.
    protected string? Info
    {
        get => _info;
        set
        {
            _info = value;
            if (!string.IsNullOrEmpty(value))
                Feedback.Success(value);
        }
    }

    // Something typed and not saved: leaving the page asks first. Back to
    // false once it is saved or given up.
    protected bool Dirty
    {
        get => Unsaved.Has(this);
        set => Unsaved.Set(this, value);
    }

    // Before replacing what is being edited inside the page (another role,
    // another day): true when nothing would be lost, or the user agrees.
    protected Task<bool> ConfirmLeaveAsync() => Unsaved.ConfirmLeaveAsync();

    // title names the object, impact says what changes: « Supprimer le rôle
    // « Chef » ? », « Il est donné à 4 comptes. ».
    protected Task<bool> ConfirmAsync(string title, string? impact = null, string yes = "Supprimer", bool danger = true)
        => Feedback.AskAsync(new Question(title, impact, yes, "Annuler", danger));

    // A success that can be taken back for a few seconds. undo goes through
    // Run() like any other operation.
    protected void Done(string message, Func<Task> undo)
    {
        _info = message;
        Feedback.Success(message, "Annuler", () => InvokeAsync(async () =>
        {
            await undo();
            StateHasChanged();
        }));
    }

    protected Task<bool> Run(Func<Task> action, string? success = null) => RunAsync(action, success, null);

    // The export going on (ExportProgress draws it): one at a time.
    protected bool Exporting { get; private set; }
    protected int? ExportPercent { get; private set; }

    // Builds a file and hands it to the browser, the bar showing meanwhile.
    // build is called on the screen's thread: heavy work goes in a Task.Run.
    protected async Task<bool> Export(IJSRuntime js,
        Func<IProgress<int>, Task<(string Name, string Mime, byte[] Bytes)>> build, string? success = null)
    {
        if (Exporting)
            return false;
        (Exporting, ExportPercent) = (true, null);
        // Said on the screen's thread. A step arriving after the end is ignored.
        var progress = new Progress<int>(percent =>
        {
            if (Exporting && percent > (ExportPercent ?? -1))
            {
                ExportPercent = percent;
                StateHasChanged();
            }
        });
        StateHasChanged();
        try
        {
            return await Run(async () =>
            {
                var (name, mime, bytes) = await build(progress);
                ExportPercent = 100;
                StateHasChanged();
                // Sent in pieces: one message for a large file would hold up the connection.
                // A year of production is several MB: more than the usual minute.
                using var content = new DotNetStreamReference(new MemoryStream(bytes));
                await js.InvokeVoidAsync("spigaDownloadStream", TimeSpan.FromMinutes(10), name, mime, content);
            }, success);
        }
        finally
        {
            (Exporting, ExportPercent) = (false, null);
            StateHasChanged();
        }
    }

    // Run() for reading the page's data: after a failure, « Réessayer » and
    // the automatic retry run this same read again and keep the page.
    protected Task<bool> Load(Func<Task> load)
        => RunAsync(load, null, () => InvokeAsync(async () =>
        {
            await Load(load);
            StateHasChanged();
        }));

    // A read made by a timer, not asked by the user: no message is shown nor
    // cleared, the figures on screen stay. False = not read.
    protected async Task<bool> Refresh(Func<Task> load)
    {
        if (Session.Actor == null || Session.IsLocked)
            return false;
        try
        {
            await load();
            if (Session.Actor == null)
                return false;
            Redraw();
            return true;
        }
        catch (Exception ex)
        {
            if (Session.Actor != null && !IsCancelled(ex))
                AppLogger.Log($"{GetType().Name}, actualisation : {ex.Message}");
            return false;
        }
    }

    // Called by a timer or by another component (AutoRefresh): the page is
    // not drawn again by itself, and would keep its old figures.
    protected virtual void Redraw() => StateHasChanged();

    private async Task<bool> RunAsync(Func<Task> action, string? success, Func<Task>? retry)
    {
        Error = null;
        Info = null;
        // Signed out while the page was still loading: nothing to load any
        // more, and no error to show to the next person.
        if (Session.Actor == null)
            return false;
        // Locked: nothing is read nor written behind the lock. The operation
        // goes on once unlocked (one per page: a refresh every 15 s must not
        // pile up over a night).
        if (Session.IsLocked)
        {
            if (_waitingForUnlock)
                return false;
            _waitingForUnlock = true;
            try
            {
                await Session.WhenUnlockedAsync();
            }
            finally
            {
                _waitingForUnlock = false;
            }
            if (Session.Actor == null)
                return false;
        }
        try
        {
            await action();
            if (Feedback.Failure is { } failure && ReferenceEquals(failure.Owner, this) && failure.What.Equals(action.Method))
                Feedback.SetFailure(null);
            Info = success;
            return true;
        }
        catch (Exception ex) when (ex is RuleViolationException or AccessDeniedException)
        {
            Error = ex.Message;
            return false;
        }
        catch (Exception) when (Session.Actor == null)
        {
            return false;
        }
        // Another read asked meanwhile, the page closed: the caller's business.
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsCancelled(ex))
        {
            throw new OperationCanceledException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Fail(ex, writing: success != null, retry, action.Method);
            return false;
        }
    }

    // SQL Server reports a cancelled command as an error of its own.
    private static bool IsCancelled(Exception ex)
        => ex is OperationCanceledException or SqlException { Number: 0, Class: 11 };

    private void Fail(Exception ex, bool writing, Func<Task>? retry, object what)
    {
        AppLogger.Log($"{GetType().Name} : {ex}");
        // The words of the database or of the system stay in the log.
        var text = PlainError.IsDatabase(ex)
            ? writing ? "Rien n'a été enregistré : la base de données ne répond pas. Votre saisie est toujours là, réessayez dans un instant."
                : "La base de données ne répond pas. Réessayez dans un instant."
            : "Opération impossible. " + PlainError.Log;
        // After a write, the page's own button is the retry: running it again
        // from a message could write twice.
        if (!writing)
        {
            Feedback.SetFailure(new PageFailure(text, retry ?? RebuildAsync, () => retry != null || !_touched && !Dirty, this, what));
            // Said once: in the page with « Réessayer » when it has a place
            // for it (Flash), over the page otherwise.
            if (Feedback.HasPlaceInPage)
            {
                _error = text;
                return;
            }
        }
        Error = text;
    }

    private async Task RebuildAsync()
    {
        if (await ConfirmLeaveAsync())
            Feedback.ReloadPage();
    }

    // Every click and key of the page. Refused while locked, whatever the
    // browser sends; an unexpected error is a message, not a dead page.
    async Task IHandleEvent.HandleEventAsync(EventCallbackWorkItem callback, object? arg)
    {
        if (Session.IsLocked)
            return;
        if (arg is EventArgs)
            _touched = true;
        Feedback.BeginOperation();
        try
        {
            var task = callback.InvokeAsync(arg);
            StateHasChanged();
            if (task.IsCompletedSuccessfully)
                return;
            await task;
        }
        catch (Exception ex) when (Session.Actor == null || IsCancelled(ex) || ex is JSDisconnectedException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Fail(ex, writing: false, null, callback);
        }
        StateHasChanged();
    }
}
