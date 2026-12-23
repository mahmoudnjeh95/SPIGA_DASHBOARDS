using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using Spiga.UI.Services;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Shell;

// Around the page shown (AppShell, KioskScreen): an error the page did not
// turn into a message shows a card with « Réessayer » instead of ending the
// connection (frozen clock, dead buttons), and a page that could not read
// its data at opening is built again by itself until the database answers.
public sealed class PageBoundary : ErrorBoundaryBase, IDisposable
{
    [Inject] private Feedback Feedback { get; set; } = default!;
    [Inject] private UserSession Session { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;

    private int _build;
    private bool _retrying;
    private Timer? _timer;

    protected override void OnInitialized()
    {
        Feedback.ReloadRequested += Rebuild;
        Nav.LocationChanged += OnLocationChanged;
        _timer = new Timer(_ => _ = InvokeAsync(RetryAsync), null, PageFailure.RetryEvery, PageFailure.RetryEvery);
    }

    protected override Task OnErrorAsync(Exception exception)
    {
        if (exception is not (OperationCanceledException or JSDisconnectedException))
            AppLogger.Log("Page interrompue : " + exception);
        return Task.CompletedTask;
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        if (CurrentException is null)
        {
            // Another key builds the page again from nothing.
            builder.OpenComponent<PageBuild>(0);
            builder.SetKey(_build);
            builder.AddComponentParameter(1, nameof(PageBuild.ChildContent), ChildContent);
            builder.CloseComponent();
            return;
        }
        builder.OpenElement(2, "div");
        builder.AddAttribute(3, "class", "card page-error");
        builder.AddAttribute(4, "role", "alert");
        builder.AddMarkupContent(5, "<h2>Cette page s'est interrompue</h2>");
        builder.OpenElement(6, "p");
        builder.AddContent(7, "Le détail est dans le journal de l'application : " + CurrentException.Message);
        builder.CloseElement();
        builder.OpenElement(8, "p");
        builder.OpenElement(9, "button");
        builder.AddAttribute(10, "type", "button");
        builder.AddAttribute(11, "class", "bar acc");
        builder.AddAttribute(12, "onclick", EventCallback.Factory.Create(this, Rebuild));
        builder.AddContent(13, "Réessayer");
        builder.CloseElement();
        builder.CloseElement();
        builder.CloseElement();
    }

    private void Rebuild() => _ = InvokeAsync(() =>
    {
        _build++;
        if (CurrentException is null)
            StateHasChanged();
        else
            Recover();
    });

    private async Task RetryAsync()
    {
        if (_retrying || Session.IsLocked || Session.Actor == null)
            return;
        // A hall screen has nobody to click « Réessayer ».
        if (CurrentException != null)
        {
            Rebuild();
            return;
        }
        if (Feedback.Failure is not { } failure || !failure.Alone())
            return;
        _retrying = true;
        try
        {
            await failure.Retry();
        }
        finally
        {
            _retrying = false;
        }
    }

    // Another page: the failure of the one before is not its own.
    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => _ = InvokeAsync(() =>
    {
        if (CurrentException is not null)
            Recover();
    });

    public void Dispose()
    {
        _timer?.Dispose();
        Feedback.ReloadRequested -= Rebuild;
        Nav.LocationChanged -= OnLocationChanged;
    }

    private sealed class PageBuild : ComponentBase
    {
        [Parameter] public RenderFragment? ChildContent { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, ChildContent);
    }
}
