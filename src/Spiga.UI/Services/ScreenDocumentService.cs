using Spiga.Core.Security;
using SkiaSharp;

namespace Spiga.UI.Services;

// The document of the web dashboard and the Écran TV (consignes,
// instructions, document qualité): a PDF imported in Paramètres > Affichage,
// kept in the application database (AppSettings, SettingKeys.ScreenDocument)
// so every screen shows it, browsers and TV kiosks alike, with no file path
// to share between PCs. Its first page is shown as an image, as on the
// desktop kiosk (PdfSlideViewModel).
public sealed record ScreenDocument(string Name, byte[] Content, DateTime ImportedAt, string ImportedBy);

// What the document slide shows: the page as an image (data: URL), or why not.
public sealed record DocumentSlide(string Name, DateTime ImportedAt, string? Image, string? Problem);

public sealed class ScreenDocumentService(ISettingsStore store, TimeProvider clock)
{
    // 15 MB: a few pages of consignes; the database row holds it as base64.
    public const long MaxBytes = 15 * 1024 * 1024;

    // Read again at most every minute: an import on another PC (or the web
    // site) reaches every screen within that time; an import here at once.
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(1);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    // One reference, so screens reading while another imports never see half of it.
    private sealed record Cached(DateTime ReadAt, DocumentSlide? Slide);
    private static volatile Cached? _cache;

    public static string Key => SettingKeys.ScreenDocument;

    // The document now, null when none was imported.
    public async Task<DocumentSlide?> CurrentAsync(CancellationToken cancel = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (_cache is { } hit && now - hit.ReadAt < Kept)
            return hit.Slide;
        await Gate.WaitAsync(cancel);
        try
        {
            if (_cache is { } again && now - again.ReadAt < Kept)
                return again.Slide;
            var document = await store.GetAsync<ScreenDocument>(Key);
            DocumentSlide? slide = null;
            if (document is { Content.Length: > 0 })
            {
                // Rendered once per import, not on every rotation.
                slide = _cache?.Slide is { } old && old.ImportedAt == document.ImportedAt && old.Name == document.Name
                    ? old
                    : await Task.Run(() => Render(document), cancel);
            }
            _cache = new Cached(now, slide);
            return slide;
        }
        finally
        {
            Gate.Release();
        }
    }

    // Whether the deck has a document slide (cached: called on every rebuild).
    public async Task<bool> HasDocumentAsync() => await CurrentAsync() != null;

    // Imports the PDF: checked, rendered (a file the renderer can't read is
    // refused here rather than shown broken on every screen), then saved.
    // Returns the problem, null when imported.
    public async Task<string?> ImportAsync(Stream pdf, string fileName, string importedBy, CancellationToken cancel = default)
    {
        using var buffer = new MemoryStream();
        await pdf.CopyToAsync(buffer, cancel);
        var bytes = buffer.ToArray();
        if (bytes.Length == 0)
            return "Le fichier est vide.";
        if (bytes.Length > MaxBytes)
            return $"Le fichier dépasse {MaxBytes / 1024 / 1024} Mo.";
        if (!LooksLikePdf(bytes))
            return "Le fichier choisi n'est pas un PDF valide.";

        var document = new ScreenDocument(Path.GetFileName(fileName), bytes, clock.GetLocalNow().DateTime, importedBy);
        var slide = await Task.Run(() => Render(document), cancel);
        if (slide.Image == null)
            return slide.Problem ?? "Impossible de lire ce PDF.";

        await store.SetAsync(Key, document, importedBy);
        _cache = new Cached(clock.GetUtcNow().UtcDateTime, slide);
        return null;
    }

    // No document any more: the slide leaves the rotation. An empty record,
    // the settings store has no delete.
    public async Task RemoveAsync(string removedBy)
    {
        await store.SetAsync(Key, new ScreenDocument("", Array.Empty<byte>(), clock.GetLocalNow().DateTime, removedBy), removedBy);
        _cache = new Cached(clock.GetUtcNow().UtcDateTime, null);
    }

    private static DocumentSlide Render(ScreenDocument document)
    {
        if (!LooksLikePdf(document.Content))
            return new DocumentSlide(document.Name, document.ImportedAt, null, "Le document enregistré n'est pas un PDF valide.");
        // The PDF renderer runs on the desktop and the web server, never in a browser.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return new DocumentSlide(document.Name, document.ImportedAt, null, "Affichage des PDF non disponible sur ce système.");
        try
        {
            // Page 1, as on the desktop kiosk; 150 dpi is sharp on a 1080p TV.
            using var bitmap = PDFtoImage.Conversion.ToImage(document.Content, page: new Index(0),
                options: new PDFtoImage.RenderOptions(Dpi: 150, WithAnnotations: true, BackgroundColor: SKColors.White));
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return new DocumentSlide(document.Name, document.ImportedAt, "data:image/png;base64," + Convert.ToBase64String(png.ToArray()), null);
        }
        catch (Exception ex)
        {
            SpigaDashboards.App.Services.AppLogger.Log($"Document des écrans non lu ({document.Name}) : {ex.Message}");
            return new DocumentSlide(document.Name, document.ImportedAt, null, $"Impossible d'afficher le document : {ex.Message}");
        }
    }

    // The renderer is native code: a file that isn't a PDF can bring the
    // whole process down, so the header is checked first (as the kiosk does).
    private static bool LooksLikePdf(byte[] bytes) => bytes.Length >= 5 && bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8);
}
