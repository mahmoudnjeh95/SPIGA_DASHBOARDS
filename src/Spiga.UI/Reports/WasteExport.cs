using ClosedXML.Excel;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using Spiga.Core;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;

namespace Spiga.UI.Services;

// Excel / PDF of the Déchets screen: the report as shown (same period, same
// filters), then every entry behind it. The report was read inside the
// "Déchets : voir" scope, so nothing outside it can be in the file.
public static class WasteExport
{
    public const string Permission = "dechets:exporter";

    // The export right must cover at least what the page shows.
    public static bool Allowed(Actor actor) => actor.Covers(Permission, WasteDashboard.View);

    // period, filters: as written on the screen. nameOf: the name of a machine.
    public static (string Name, string Mime, byte[] Bytes) Build(
        Actor actor, WasteReport report, string period, string filters, Func<string, string> nameOf, DateTime now, bool pdf, Func<string?, string>? personOf = null,
        IProgress<int>? progress = null)
    {
        var steps = new ExportSteps(progress);
        personOf ??= login => login ?? "";
        if (!Allowed(actor))
            throw new AccessDeniedException("Vos rôles ne permettent pas d'exporter les déchets.");
        if (report.Entries.Count == 0)
            throw new RuleViolationException("Aucune saisie à exporter sur la période et les filtres choisis.");
        var name = $"dechets_{report.Filter.From:yyyyMMdd}_{report.Filter.To.AddDays(-1):yyyyMMdd}";
        steps.At(0);
        (string, string, byte[]) file = pdf
            ? (name + ".pdf", "application/pdf", Pdf(report, period, filters, nameOf, now, personOf, steps))
            : (name + ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Excel(report, period, filters, nameOf, now, personOf, steps));
        steps.At(100);
        return file;
    }

    private static string Place(WasteEntry e, Func<string, string> nameOf) => e.MachineId is { } id ? nameOf(id) : Sectors.Label(e.Sector);

    private static string KindLabel(WasteEntry e) => e.Kind == WasteKind.Emballage ? "Emballage" : "Produit";

    private static IEnumerable<(string Title, string First, List<WasteGroup> Rows)> Breakdowns(WasteReport r) => new[]
    {
        ("Par jour", "Jour", r.Days), ("Par machine", "Machine", r.Machines), ("Par secteur", "Secteur", r.Sectors),
        ("Par équipe", "Équipe", r.Teams), ("Par poste", "Poste", r.Shifts), ("Par motif", "Motif", r.Reasons),
    };

    // ---------- Excel ----------

    private static byte[] Excel(WasteReport r, string period, string filters, Func<string, string> nameOf, DateTime now, Func<string?, string> personOf, ExportSteps steps)
    {
        using var book = new XLWorkbook();
        var t = r.Total;
        var top = book.Worksheets.Add("Synthèse");
        var lines = new (string, XLCellValue)[]
        {
            ("Déchets", period), ("Filtres", filters.Length == 0 ? "aucun" : filters), ("Journées", Period.DayRule), ("Généré le", now),
            ("Déchet emballage (kg)", t.PackagingKg), ("Déchet emballage (% production)", Cell(t.PackagingPercent)),
            ("Déchet produit (kg)", r.ProductInScope ? t.ProductKg : "hors du périmètre du compte"), ("Déchet produit (% production)", Cell(t.ProductPercent)),
            ("Production conditionnée (kg)", r.ProductionError == null ? t.ProductionKg : "base de production injoignable"),
            ("Saisies", t.Entries), ("dont " + WasteStatuses.Label(WasteStatus.Brouillon).ToLowerInvariant(), t.ToValidate),
            ("dont renvoyées", t.Returned),
        };
        for (var i = 0; i < lines.Length; i++)
        {
            top.Cell(i + 1, 1).Value = lines[i].Item1;
            top.Cell(i + 1, 2).Value = lines[i].Item2;
        }
        top.Column(1).Style.Font.Bold = true;
        top.Column(2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        top.Columns().AdjustToContents();

        foreach (var (title, first, rows) in Breakdowns(r))
            Table(book.Worksheets.Add(title),
                new[] { first, "Production (kg)", "Emballage (kg)", "Emballage (%)", "Emballage (kg/t)", "Produit (kg)", "Produit (%)", "Produit (kg/t)", "Saisies", "À valider", "Renvoyées" },
                rows.Select(g => new XLCellValue[]
                {
                    g.Label, g.ProductionKg > 0 ? g.ProductionKg : Blank.Value, g.PackagingKg, Cell(g.PackagingPercent), Cell(g.PackagingPercent * 10), g.ProductKg, Cell(g.ProductPercent), Cell(g.ProductPercent * 10),
                    g.Entries, g.ToValidate, g.Returned,
                }));

        Table(book.Worksheets.Add("Saisies"),
            new[] { "N°", "Date", "Poste", "Équipe", "Type", "Machine / secteur", "Quantité (kg)", "Motif", "Commentaire", "État", "Saisi par", "Validé par" },
            steps.Over(r.Entries, 10, 70).Select(e => new XLCellValue[]
            {
                e.Id, e.ProductionDate, Shifts.Label(e.ShiftId), e.Team, KindLabel(e), Place(e, nameOf), e.QuantityKg, e.Reason, e.Comment,
                WasteStatuses.Label(e.Status), personOf(e.CreatedBy), personOf(e.ValidatedBy),
            }));
        steps.At(80);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }

    private static XLCellValue Cell(double? value) => value is { } v ? Math.Round(v, 4) : Blank.Value;

    private static void Table(IXLWorksheet sheet, string[] headers, IEnumerable<XLCellValue[]> rows)
    {
        for (var c = 0; c < headers.Length; c++)
            sheet.Cell(1, c + 1).Value = headers[c];
        var line = 1;
        foreach (var row in rows)
        {
            line++;
            for (var c = 0; c < row.Length; c++)
                sheet.Cell(line, c + 1).Value = row[c];
        }
        sheet.Range(1, 1, 1, headers.Length).Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#DCE6F1"));
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, line, headers.Length).SetAutoFilter();
        sheet.Columns().AdjustToContents(1, Math.Min(line, 200));
    }

    // ---------- PDF ----------

    private const double Width = 842, Height = 595, Margin = 30, Line = 17;
    private static readonly XFont TitleFont = new("Arial", 16, XFontStyle.Bold);
    private static readonly XFont HeadFont = new("Arial", 11, XFontStyle.Bold);
    private static readonly XFont BoldFont = new("Arial", 8.5, XFontStyle.Bold);
    private static readonly XFont TextFont = new("Arial", 8.5, XFontStyle.Regular);
    private static readonly XBrush HeadFill = new XSolidBrush(XColor.FromArgb(0xDC, 0xE6, 0xF1));
    private static readonly XPen Grid = new(XColor.FromArgb(0xBB, 0xBB, 0xBB), 0.5);

    // The PDF's Arial may not draw the narrow no-break space of fr-FR.
    private static string Plain(string text) => text.Replace('\u202F', ' ').Replace('\u00A0', ' ');

    private static byte[] Pdf(WasteReport r, string period, string filters, Func<string, string> nameOf, DateTime now, Func<string?, string> personOf, ExportSteps steps)
    {
        var document = new PdfDocument();
        document.Info.Title = "Déchets";
        XGraphics? g = null;
        double y = 0;

        void NewPage()
        {
            g?.Dispose();
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(Width);
            page.Height = XUnit.FromPoint(Height);
            g = XGraphics.FromPdfPage(page);
            Text("Déchets", TitleFont, Margin, 20, 200);
            Text($"{period}{(filters.Length == 0 ? "" : " · " + filters)}", TextFont, Margin, 42, 560);
            Text($"Généré le {now:dd/MM/yyyy HH:mm} · {Period.DayRule} · page {document.PageCount}", TextFont, Width - Margin - 300, 24, 300, right: true);
            y = 64;
        }

        void Text(string text, XFont font, double x, double top, double width, bool right = false)
        {
            text = Plain(text);
            if (g!.MeasureString(text, font).Width > width)
            {
                while (text.Length > 1 && g.MeasureString(text + "…", font).Width > width)
                    text = text[..^1];
                text += "…";
            }
            g.DrawString(text, font, XBrushes.Black, new XRect(x, top, width, Line), right ? XStringFormats.TopRight : XStringFormats.TopLeft);
        }

        void Rows(string title, (string Header, double Width, bool Right)[] columns, IEnumerable<string[]> rows)
        {
            void Head()
            {
                Text(title, HeadFont, Margin, y, 500);
                y += 18;
                var hx = Margin;
                foreach (var (header, width, right) in columns)
                {
                    g!.DrawRectangle(Grid, HeadFill, hx, y, width, Line);
                    Text(header, BoldFont, hx + 3, y + 3, width - 6, right);
                    hx += width;
                }
                y += Line;
            }

            if (y + 18 + 3 * Line > Height - Margin)
                NewPage();
            Head();
            foreach (var row in rows)
            {
                if (y + Line > Height - Margin)
                {
                    NewPage();
                    Head();
                }
                var x = Margin;
                for (var c = 0; c < columns.Length; c++)
                {
                    g!.DrawRectangle(Grid, x, y, columns[c].Width, Line);
                    Text(row[c], TextFont, x + 3, y + 3, columns[c].Width - 6, columns[c].Right);
                    x += columns[c].Width;
                }
                y += Line;
            }
            y += 14;
        }

        NewPage();
        var t = r.Total;
        Text($"Emballage : {Fmt.Kg(t.PackagingKg)} ({Fmt.SharePct(t.PackagingPercent)})     "
             + (r.ProductInScope ? $"Produit : {Fmt.Kg(t.ProductKg)} ({Fmt.SharePct(t.ProductPercent)})     " : "Produit : hors du périmètre du compte     ")
             + $"Production conditionnée : {(t.ProductionKg > 0 ? Fmt.Mass(t.ProductionKg) : Fmt.Missing)}     "
             + $"{Plural.Of(t.Entries, "saisie")}{(t.Open is { } open ? ", dont " + open : "")}", HeadFont, Margin, y, Width - 2 * Margin);
        y += 26;

        foreach (var (title, first, rows) in Breakdowns(r))
            Rows(title, new[] { (first, 190.0, false), ("Production", 90, true), ("Emballage", 90, true), ("% production", 90, true), ("Produit", 90, true), ("% production", 90, true), ("Saisies", 142, false) },
                rows.Select(w => new[]
                {
                    w.Label, w.ProductionKg > 0 ? Fmt.Mass(w.ProductionKg) : "—", Fmt.Kg(w.PackagingKg), w.PackagingPercent == null ? "—" : Fmt.SharePct(w.PackagingPercent),
                    w.ProductKg > 0 ? Fmt.Kg(w.ProductKg) : "—", w.ProductKg > 0 && w.ProductPercent != null ? Fmt.SharePct(w.ProductPercent) : "—", w.EntriesText,
                }));
        Rows("Saisies", new[] { ("N°", 40.0, true), ("Date", 58, false), ("Poste", 62, false), ("Équipe", 62, false), ("Type", 58, false), ("Machine / secteur", 110, false),
                ("Quantité", 62, true), ("Motif · commentaire", 200, false), ("État", 60, false), ("Saisi par", 70, false) },
            steps.Over(r.Entries, 10, 90).Select(e => new[]
            {
                e.Id.ToString(), e.ProductionDate.ToString("dd/MM/yyyy"), Shifts.Label(e.ShiftId), e.Team, KindLabel(e), Place(e, nameOf), Fmt.KgExact(e.QuantityKg),
                e.Reason + (string.IsNullOrWhiteSpace(e.Comment) ? "" : " · " + e.Comment), WasteStatuses.Label(e.Status), personOf(e.CreatedBy),
            }));
        g?.Dispose();
        steps.At(95);
        using var output = new MemoryStream();
        document.Save(output, false);
        return output.ToArray();
    }
}
