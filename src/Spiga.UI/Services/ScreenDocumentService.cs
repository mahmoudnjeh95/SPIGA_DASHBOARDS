using System.Text;
using Spiga.Core.Security;
using SkiaSharp;

namespace Spiga.UI.Services;

// The document of the web dashboard and the Écran TV (consignes,
// instructions, document qualité, an announcement): a PDF, an image or a
// text file, imported from any kiosk / TV PC or by an account allowed to
// launch the Écran TV (or Paramètres), kept in the application database (AppSettings,
// SettingKeys.ScreenDocument) so every screen shows it, browsers and TV
// kiosks alike, with no file path to share between PCs. A PDF shows its
// first page, as on the desktop kiosk (PdfSlideViewModel).
public sealed record ScreenDocument(string Name, byte[] Content, DateTime ImportedAt, string ImportedBy);

public enum DocumentKind { Pdf, Image, Text }

// What the document slide shows: an image (data: URL, the PDF page or the
// picture), a text, or why not.
public sealed record DocumentSlide(string Name, DocumentKind? Kind, DateTime ImportedAt, string ImportedBy, string? Image, string? Text, string? Problem)
{
    public string KindLabel => Kind switch
    {
        DocumentKind.Pdf => "PDF",
        DocumentKind.Image => "image",
        DocumentKind.Text => "texte",
        _ => "fichier",
    };
}

public sealed class ScreenDocumentService(ISettingsStore store, TimeProvider clock)
{
    // 15 MB: a few pages of consignes or a photo; the row holds it as base64.
    public const long MaxBytes = 15 * 1024 * 1024;
    // A text slide is read from across the hall: a page, not a book.
    public const int MaxTextChars = 3000;

    // What the file picker offers.
    public const string Accept = "application/pdf,.pdf,image/png,image/jpeg,image/gif,image/webp,image/bmp,.png,.jpg,.jpeg,.gif,.webp,.bmp,text/plain,.txt";

    // Pictures larger than this are scaled down once, at import: the TV is
    // 1920 x 1080 and the slide is sent to every screen showing it.
    private const int MaxImageSide = 2560;

    // Read again at most every minute: an import on another PC (or the web
    // site) reaches every screen within that time; an import here at once.
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(1);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    // One reference, so screens reading while another imports never see half of it.
    private sealed record Cached(DateTime ReadAt, DocumentSlide? Slide);
    private static volatile Cached? _cache;

    public static string Key => SettingKeys.ScreenDocument;

    // Who may import or remove it: an account allowed to launch the Écran
    // TV on the whole plant, or to change Paramètres; and the kiosk and TV
    // PCs of the installed application without sign-in (ScreenAccount has
    // the Écran TV right): the document is the screens' own, imported from
    // the kiosk it shows on. isScreen is kept for the callers: a hall
    // screen exists only in the desktop application, never in a browser.
    public static bool CanEdit(Actor? actor, bool isScreen)
        => actor != null && (actor.CanEverywhere(Perm.EcranTv) || NativePages.IsAllowed(actor, NativePage.Settings));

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

    // Imports the file: checked and rendered (a file that can't be shown is
    // refused here rather than shown broken on every screen), then saved.
    // Returns the problem, null when imported.
    public async Task<string?> ImportAsync(Stream file, string fileName, Actor actor, bool isScreen, CancellationToken cancel = default)
    {
        if (!CanEdit(actor, isScreen))
            throw new AccessDeniedException("Importer le document des écrans demande le droit « Lancer l'écran TV » sur toute l'usine.");
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancel);
        var bytes = buffer.ToArray();
        if (bytes.Length == 0)
            return "Le fichier est vide.";
        if (bytes.Length > MaxBytes)
            return $"Le fichier dépasse {MaxBytes / 1024 / 1024} Mo.";

        var name = Path.GetFileName(fileName);
        var kind = KindOf(bytes, name);
        if (kind == null)
            return "Format non pris en charge : un PDF, une image (PNG, JPEG, GIF, WebP, BMP) ou un fichier texte (.txt).";
        // A large picture is stored already scaled down.
        if (kind == DocumentKind.Image)
            bytes = await Task.Run(() => ShrinkImage(bytes), cancel);

        var document = new ScreenDocument(name, bytes, clock.GetLocalNow().DateTime, actor.Login);
        var slide = await Task.Run(() => Render(document), cancel);
        if (slide.Problem != null)
            return slide.Problem;

        await store.SetAsync(Key, document, actor.Login);
        _cache = new Cached(clock.GetUtcNow().UtcDateTime, slide);
        return null;
    }

    // No document any more: the slide leaves the rotation. An empty record,
    // the settings store has no delete.
    public async Task RemoveAsync(Actor actor, bool isScreen)
    {
        if (!CanEdit(actor, isScreen))
            throw new AccessDeniedException("Retirer le document des écrans demande le droit « Lancer l'écran TV » sur toute l'usine.");
        await store.SetAsync(Key, new ScreenDocument("", Array.Empty<byte>(), clock.GetLocalNow().DateTime, actor.Login), actor.Login);
        _cache = new Cached(clock.GetUtcNow().UtcDateTime, null);
    }

    // By its content (a renamed file is still what it is); text by its name.
    public static DocumentKind? KindOf(byte[] bytes, string name)
    {
        if (LooksLikePdf(bytes))
            return DocumentKind.Pdf;
        if (ImageFormat(bytes) != null)
            return DocumentKind.Image;
        if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && Array.IndexOf(bytes, (byte)0) < 0)
            return DocumentKind.Text;
        return null;
    }

    private static DocumentSlide Render(ScreenDocument document)
    {
        var kind = KindOf(document.Content, document.Name);
        DocumentSlide Slide(string? image = null, string? text = null, string? problem = null)
            => new(document.Name, kind, document.ImportedAt, document.ImportedBy, image, text, problem);
        try
        {
            switch (kind)
            {
                case DocumentKind.Pdf:
                    // The PDF renderer runs on the desktop and the web server, never in a browser.
                    if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
                        return Slide(problem: "Affichage des PDF non disponible sur ce système.");
                    // Page 1, as on the desktop kiosk; 150 dpi is sharp on a 1080p TV.
                    using (var bitmap = PDFtoImage.Conversion.ToImage(document.Content, page: new Index(0),
                               options: new PDFtoImage.RenderOptions(Dpi: 150, WithAnnotations: true, BackgroundColor: SKColors.White)))
                    using (var png = bitmap.Encode(SKEncodedImageFormat.Png, 100))
                        return Slide(image: DataUrl("image/png", png.ToArray()));
                case DocumentKind.Image:
                    return ImageFormat(document.Content) is { } format
                        ? Slide(image: DataUrl(MimeOf(format), document.Content))
                        : Slide(problem: "Image illisible.");
                case DocumentKind.Text:
                    var text = ReadText(document.Content).Trim();
                    if (text.Length == 0)
                        return Slide(problem: "Le fichier texte est vide.");
                    if (text.Length > MaxTextChars)
                        return Slide(problem: $"Le texte est trop long pour un écran ({text.Length} caractères, {MaxTextChars} au plus).");
                    return Slide(text: text);
                default:
                    return Slide(problem: "Format non pris en charge.");
            }
        }
        catch (Exception ex)
        {
            SpigaDashboards.App.Services.AppLogger.Log($"Document des écrans non lu ({document.Name}) : {ex.Message}");
            return Slide(problem: $"Impossible d'afficher le document : {ex.Message}");
        }
    }

    // UTF-8 (with or without BOM), else the Windows encoding Notepad used to save in.
    public static string ReadText(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static SKEncodedImageFormat? ImageFormat(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null)
            return null;
        return codec.EncodedFormat is SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Gif
            or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Bmp
            ? codec.EncodedFormat
            : null;
    }

    private static string MimeOf(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Jpeg => "image/jpeg",
        SKEncodedImageFormat.Gif => "image/gif",
        SKEncodedImageFormat.Webp => "image/webp",
        SKEncodedImageFormat.Bmp => "image/bmp",
        _ => "image/png",
    };

    // A picture over MaxImageSide (a phone photo): scaled down, as JPEG
    // (PNG when it has transparency). A BMP: as PNG. Others kept as they
    // are (an animated GIF stays animated).
    private static byte[] ShrinkImage(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null)
            return bytes;
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        var large = Math.Max(width, height) > MaxImageSide;
        var bmp = codec.EncodedFormat == SKEncodedImageFormat.Bmp;
        if (!large && !bmp)
            return bytes;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap == null)
            return bytes;
        var scale = large ? (double)MaxImageSide / Math.Max(width, height) : 1;
        using var sized = scale < 1
            ? bitmap.Resize(new SKImageInfo(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale))), SKFilterQuality.High)
            : bitmap.Copy();
        if (sized == null)
            return bytes;
        var jpeg = !bmp && (codec.Info.AlphaType == SKAlphaType.Opaque || codec.EncodedFormat == SKEncodedImageFormat.Jpeg);
        using var image = SKImage.FromBitmap(sized);
        using var encoded = jpeg ? image.Encode(SKEncodedImageFormat.Jpeg, 88) : image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static string DataUrl(string mime, byte[] bytes) => $"data:{mime};base64,{Convert.ToBase64String(bytes)}";

    // The renderer is native code: a file that isn't a PDF can bring the
    // whole process down, so the header is checked first (as the kiosk does).
    private static bool LooksLikePdf(byte[] bytes) => bytes.Length >= 5 && bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8);
}
