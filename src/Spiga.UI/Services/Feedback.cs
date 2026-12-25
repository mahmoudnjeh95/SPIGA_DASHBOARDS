namespace Spiga.UI.Services;

public enum ToastKind { Success, Info, Warning, Error }

// One message over the page (ToastHost). Action: a button in it (« Annuler »,
// « Réessayer »...); the message closes once it has run.
public sealed record Toast(long Id, ToastKind Kind, string Text, TimeSpan Life, string? ActionLabel = null, Func<Task>? Action = null);

// A question asked over the page (ConfirmHost). Title names the object
// (« Supprimer le rôle « Chef » ? »), Impact says what it changes.
public sealed record Question(string Title, string? Impact, string Yes, string No, bool Danger);

// A page that could not read or write its data: its message, and how to try
// again. Alone: whether it may be tried again by itself every RetryEvery
// (PageBoundary): not once someone has started to work on the page.
public sealed record PageFailure(string Text, Func<Task> Retry, Func<bool> Alone, object Owner, object What)
{
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(30);
}

// What the screens tell the user, one per window / browser tab: the messages
// over the page, the confirmation, the failure of the page shown. A message
// belongs to the session, not to the page: it survives the reload of the
// list behind it. SpigaPage is the usual way in (Info, Error, Done, Confirm).
public sealed class Feedback
{
    private const int MaxShown = 4;
    private readonly List<Toast> _toasts = new();
    private readonly object _lock = new();
    private long _next;
    private TaskCompletionSource<bool>? _answer;

    public event Action? Changed;

    // The page shown must be built again from nothing (PageBoundary).
    public event Action? ReloadRequested;

    public IReadOnlyList<Toast> Toasts
    {
        get { lock (_lock) return _toasts.ToList(); }
    }

    public Question? Asked { get; private set; }
    public PageFailure? Failure { get; private set; }

    // What was shown before the click in progress: a success removes these
    // errors (they were about the try before), never one of the same click
    // (« 3 validées », « n°5 refusée »).
    private long _before;

    public void BeginOperation()
    {
        lock (_lock)
            _before = _next;
    }

    // Pages with a <Flash>: a failed read is said there, not twice.
    private int _places;
    public bool HasPlaceInPage => _places > 0;
    public void AddPlace() => Interlocked.Increment(ref _places);
    public void RemovePlace() => Interlocked.Decrement(ref _places);

    public void Success(string text, string? actionLabel = null, Func<Task>? action = null)
    {
        lock (_lock)
            _toasts.RemoveAll(t => t.Kind == ToastKind.Error && t.Id <= _before);
        Show(ToastKind.Success, text, actionLabel, action);
    }

    // An error said better elsewhere (the notice of a conflict).
    public void DismissError(string text)
    {
        lock (_lock)
            if (_toasts.RemoveAll(t => t.Kind == ToastKind.Error && t.Text == text) == 0)
                return;
        Changed?.Invoke();
    }
    public void Inform(string text) => Show(ToastKind.Info, text);
    public void Warn(string text) => Show(ToastKind.Warning, text);
    public void Fail(string text, string? actionLabel = null, Func<Task>? action = null) => Show(ToastKind.Error, text, actionLabel, action);

    // The same message again takes the place of the first (a refresh failing
    // every minute must not pile up).
    public void Show(ToastKind kind, string text, string? actionLabel = null, Func<Task>? action = null)
    {
        lock (_lock)
        {
            _toasts.RemoveAll(t => t.Kind == kind && t.Text == text);
            _toasts.Add(new Toast(++_next, kind, text, LifeOf(kind, text, action != null), actionLabel, action));
            if (_toasts.Count > MaxShown)
                _toasts.RemoveAt(0);
        }
        Changed?.Invoke();
    }

    // Long enough to be read: 60 ms a character, at least 6 s; an error or a
    // message with a button stays longer. The pointer or the focus on it
    // holds it (ToastItem).
    public static TimeSpan LifeOf(ToastKind kind, string text, bool hasAction)
    {
        var seconds = Math.Clamp(3 + text.Length * 0.06, 6, 15);
        if (kind is ToastKind.Error or ToastKind.Warning)
            seconds = Math.Max(seconds, 12);
        return TimeSpan.FromSeconds(hasAction ? Math.Max(seconds, 10) : seconds);
    }

    public void Dismiss(long id)
    {
        lock (_lock)
            if (_toasts.RemoveAll(t => t.Id == id) == 0)
                return;
        Changed?.Invoke();
    }

    // True = confirmed. A second question answers « no » to the first.
    public Task<bool> AskAsync(Question question)
    {
        _answer?.TrySetResult(false);
        var answer = _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Asked = question;
        Changed?.Invoke();
        return answer.Task;
    }

    public void Answer(bool yes)
    {
        var answer = _answer;
        _answer = null;
        Asked = null;
        Changed?.Invoke();
        answer?.TrySetResult(yes);
    }

    public void SetFailure(PageFailure? failure)
    {
        if (Equals(Failure, failure))
            return;
        Failure = failure;
        Changed?.Invoke();
    }

    public void ReloadPage()
    {
        Failure = null;
        ReloadRequested?.Invoke();
    }

    // Sign-out: nothing of one person is left for the next.
    public void Clear()
    {
        lock (_lock)
            _toasts.Clear();
        Failure = null;
        Answer(false);
    }
}

// What is typed and not saved yet (SpigaPage.Dirty), and the question before
// losing it (LeaveGuard: menu, links, browser's Back, sign-out, tab closed).
public sealed class UnsavedChanges(Feedback feedback)
{
    public const string Title = "Modifications non enregistrées";

    private readonly HashSet<object> _owners = new(ReferenceEqualityComparer.Instance);

    public event Action? Changed;

    public bool Active => _owners.Count > 0;

    public bool Has(object owner) => _owners.Contains(owner);

    public void Set(object owner, bool dirty)
    {
        if (dirty ? _owners.Add(owner) : _owners.Remove(owner))
            Changed?.Invoke();
    }

    public void Clear()
    {
        if (_owners.Count == 0)
            return;
        _owners.Clear();
        Changed?.Invoke();
    }

    // True: nothing to lose, or the user agrees to lose it.
    public async Task<bool> ConfirmLeaveAsync()
    {
        if (!Active)
            return true;
        if (!await feedback.AskAsync(new Question(Title, "Si vous quittez maintenant, ce que vous avez saisi sur cette page sera perdu.",
                "Quitter sans enregistrer", "Rester sur la page", Danger: true)))
            return false;
        Clear();
        return true;
    }
}
