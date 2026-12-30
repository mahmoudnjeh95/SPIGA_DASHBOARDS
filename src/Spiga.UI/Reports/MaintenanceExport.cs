using System.Globalization;
using ClosedXML.Excel;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using Spiga.Core;
using Spiga.Core.Security;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Services;

// Excel / PDF of Statistiques des arrêts and of Planification des arrêts:
// what is on the screen, same period and filters. Both were read inside the
// account's scope (its lines, its team), so nothing outside it can be in the
// file. The right is « Maintenance › Exporter », held over the same scope.
public static class MaintenanceExport
{
    // One table: a sheet in Excel, a titled table in the PDF. Widths: the
    // PDF's columns, in points.
    private sealed record Column(string Header, double Width, bool Right = false);
    private sealed record Section(string Title, Column[] Columns, List<object?[]> Rows, string Caption = "");

    public static bool Allowed(Actor actor, NativePage page) => NativePages.IsAllowed(actor, page) && NativePages.Access(actor, page).CanExport;

    private static void Demand(Actor actor, NativePage page)
    {
        if (!Allowed(actor, page))
            throw new AccessDeniedException("Vos rôles ne permettent pas d'exporter ces données de maintenance.");
    }

    // ---------- Statistiques des arrêts ----------

    // filters: as written on the screen ("PC01 · Equipe A · pannes seulement").
    public static (string Name, string Mime, byte[] Bytes) Statistics(Actor actor, StopStats s, string filters, DateTime now, bool pdf,
        IProgress<int>? progress = null)
    {
        Demand(actor, NativePage.StopStatistics);
        if (s.Count == 0)
            throw new RuleViolationException("Aucun arrêt qualifié à exporter sur la période et les filtres choisis.");
        static Section Groups(string title, string first, List<StatGroup> groups, string caption = "")
        {
            var total = groups.Sum(g => g.Minutes);
            var pareto = groups.Any(g => g.Cumul != null);
            return new Section(title,
                new[] { new Column(first, 250), new Column("Temps d'arrêt (h)", 110, true), new Column("Arrêts", 80, true), new Column("Part (%)", 80, true) }
                    .Concat(pareto ? new[] { new Column("Cumul (%)", 80, true) } : Array.Empty<Column>()).ToArray(),
                groups.Select(g => new object?[] { g.Label, Hours(g.Minutes), g.Count, total > 0 ? Math.Round(g.Minutes / total * 100, 1) : null }
                    .Concat(pareto ? new object?[] { g.Cumul is { } c ? Math.Round(c, 1) : null } : Array.Empty<object?>()).ToArray()).ToList(), caption);
        }
        var sections = new List<Section>
        {
            new("Synthèse", new[] { new Column("Indicateur", 250), new Column("Valeur", 110, true), new Column("Détail", 420) },
                s.Tiles.Select(t => new object?[] { t.Label, t.Value, (t.Delta.Length > 0 ? t.Delta + " · " : "") + t.Hint }).ToList(), s.ProductionError ?? ""),
            Groups("Pareto par composant", "Composant", s.ByComponent, s.ParetoCaption),
            Groups("Par cause", "Cause", s.ByCause),
            Groups("Par ligne", "Ligne", s.ByMachine),
            Groups("Par poste", "Poste", s.ByPoste),
            Groups("Par équipe", "Équipe", s.ByTeam),
            Groups("12 semaines", "Semaine", s.Weeks, "Quelle que soit la période choisie ; la dernière semaine est en cours."),
            new("Pannes répétitives", new[] { new Column("Ligne", 160), new Column("Composant", 180), new Column("Fois", 50, true), new Column("Temps perdu", 90, true), new Column("Règle préventive", 300) },
                s.Repeats.Select(r => new object?[] { r.MachineName, r.Component, r.Count, r.Lost, r.PlanRule ?? "aucune" }).ToList()),
        };
        // The heatmap has no place on a page of tables: Excel only.
        if (!pdf)
        {
            string[] days = { "Lundi", "Mardi", "Mercredi", "Jeudi", "Vendredi", "Samedi", "Dimanche" };
            sections.Add(new Section("Heures de début", new[] { new Column("Jour", 80) }.Concat(Enumerable.Range(0, 24).Select(h => new Column($"{h:00} h", 26, true))).ToArray(),
                Enumerable.Range(0, 7).Select(d => new object?[] { days[d] }.Concat(Enumerable.Range(0, 24).Select(h => (object?)s.Heat[d, h])).ToArray()).ToList()));
        }
        var header = $"Du {s.From:dd/MM/yyyy HH:mm} au {s.To:dd/MM/yyyy HH:mm}" + (filters.Length == 0 ? "" : " · " + filters) + " · arrêts qualifiés seulement";
        return File("statistiques_arrets", s.From, s.To, "Statistiques des arrêts", header, StopRules.Definition, sections, now, pdf, null, progress);
    }

    // ---------- Planification des arrêts ----------

    public static (string Name, string Mime, byte[] Bytes) Planning(Actor actor, PlanData d, PlanBoardView view, DateTime now, bool pdf,
        IProgress<int>? progress = null)
    {
        Demand(actor, NativePage.StopPlanning);
        if (d.Shown.Count == 0)
            throw new RuleViolationException("Aucune ligne affichée à exporter.");
        // The lines on the board; the rules keep every line, as on the screen.
        var shown = d.Shown.Select(m => m.MachineId).ToHashSet();
        var order = d.Shown.Select((m, i) => (m.MachineId, i)).ToDictionary(x => x.MachineId, x => x.i);
        var slots = d.Events.Where(e => shown.Contains(e.MachineId)).OrderBy(e => order[e.MachineId]).ThenBy(e => e.PlannedStart).ToList();
        var sections = new List<Section>
        {
            new("Maintenances et arrêts", new[] { new Column("Ligne", 120), new Column("Type", 90), new Column("Tâche / motif", 215), new Column("Début", 95), new Column("Fin", 95), new Column("Durée (h)", 55, true), new Column("État", 75), new Column("Intervenant", 80) },
                slots.Select(e => new object?[]
                {
                    d.NameOf(e.MachineId), e.IsStop ? "Arrêt planifié" : "Maintenance", e.Task, e.PlannedStart, e.ActualEnd, Hours((e.ActualEnd - e.PlannedStart).TotalMinutes),
                    e.Status == PlanStatus.Done ? (e.IsStop ? "terminé" : "réalisée") : e.PlannedEnd <= now ? (e.IsStop ? "terminé" : "non validée") : e.PlannedStart <= now ? "en cours" : "à venir",
                    e.Technician,
                }).ToList()),
            new("Pannes", new[] { new Column("Ligne", 120), new Column("Cause", 140), new Column("Composant", 150), new Column("Début", 95), new Column("Fin", 95), new Column("Durée (h)", 55, true), new Column("Équipe", 80) },
                d.Pannes.Where(q => shown.Contains(q.MachineId)).OrderBy(q => order[q.MachineId]).ThenBy(q => q.StopStart).Select(q => new object?[]
                {
                    d.NameOf(q.MachineId), StopCauses.Label(q.CauseCode), q.Component, q.StopStart, q.StopEnd, Hours(StopRules.NetMinutes(q, d.Breaks)), q.Team,
                }).ToList(), "Durées sans les pauses planifiées."),
            new("Ordres de fabrication", new[] { new Column("Ligne", 120), new Column("N°", 110), new Column("Produit", 180), new Column("Début", 95), new Column("Fin", 95), new Column("Sacs prévus", 80, true), new Column("Sacs faits", 80, true) },
                d.Orders.Where(o => shown.Contains(o.MachineId)).OrderBy(o => order[o.MachineId]).ThenBy(o => o.PlannedStart).Select(o => new object?[]
                {
                    d.NameOf(o.MachineId), o.OrderNo, o.Product, o.PlannedStart, o.PlannedEnd, o.QuantityBags, d.Produced.TryGetValue(o.Id, out var bags) ? Math.Round(bags) : null,
                }).ToList()),
            new("Préventif", new[] { new Column("Ligne", 140), new Column("Tâche", 200), new Column("Règle", 190), new Column("Échéance", 250) },
                view.Rules.Select(r => new object?[] { r.MachineName, r.Plan.Task, r.Rule, r.StatusText }).ToList()),
            new("Alertes", new[] { new Column("Ligne", 140), new Column("Alerte", 640) },
                PlanningBoard.ByLine(view.Alerts).SelectMany(g => g).Select(a => new object?[] { a.Machine, a.Text }).ToList()),
        };
        return File("planning_arrets", d.Start, d.End.AddDays(-1), "Planification des arrêts", view.RangeLabel + (d.Shown.Count < d.Machines.Count ? $" · {d.Shown.Count} lignes sur {d.Machines.Count}" : ""),
            d.ProductionError ?? "Journées de production, de 06 h à 06 h", sections, now, pdf, page => DrawBoard(page, view), progress);
    }

    // ---------- files ----------

    private static double Hours(double minutes) => Math.Round(minutes / 60, 2);

    private static (string, string, byte[]) File(string name, DateTime from, DateTime to, string title, string header, string note,
        List<Section> sections, DateTime now, bool pdf, Func<PdfPageArea, double>? first, IProgress<int>? progress)
    {
        var steps = new ExportSteps(progress);
        steps.At(0);
        // Each row written moves the bar, from 10 to 80 %.
        var (total, done) = (Math.Max(1, sections.Sum(s => s.Rows.Count)), 0);
        void Written() => steps.At(10 + (int)(70L * ++done / total));
        name = $"{name}_{from:yyyyMMdd}" + (to.Date > from.Date ? $"_{to:yyyyMMdd}" : "");
        (string, string, byte[]) file = pdf
            ? (name + ".pdf", "application/pdf", Pdf(title, header, note, sections.Where(s => s.Rows.Count > 0).ToList(), now, first, Written))
            : (name + ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Excel(title, header, note, sections, now, Written));
        steps.At(100);
        return file;
    }

    private static byte[] Excel(string title, string header, string note, List<Section> sections, DateTime now, Action written)
    {
        using var book = new XLWorkbook();
        var about = book.Worksheets.Add("À propos");
        var lines = new (string, XLCellValue)[] { (title, header), ("Note", note), ("Généré le", now) };
        for (var i = 0; i < lines.Length; i++)
            (about.Cell(i + 1, 1).Value, about.Cell(i + 1, 2).Value) = (lines[i].Item1, lines[i].Item2);
        about.Column(1).Style.Font.Bold = true;
        about.Column(2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        about.Columns().AdjustToContents();
        foreach (var s in sections)
        {
            var sheet = book.Worksheets.Add(s.Title);
            for (var c = 0; c < s.Columns.Length; c++)
                sheet.Cell(1, c + 1).Value = s.Columns[c].Header;
            for (var r = 0; r < s.Rows.Count; r++)
            {
                for (var c = 0; c < s.Columns.Length; c++)
                    sheet.Cell(r + 2, c + 1).Value = Cell(s.Rows[r][c]);
                written();
            }
            var last = s.Rows.Count + 1;
            sheet.Range(1, 1, 1, s.Columns.Length).Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#DCE6F1"));
            sheet.SheetView.FreezeRows(1);
            sheet.Range(1, 1, last, s.Columns.Length).SetAutoFilter();
            sheet.Columns().AdjustToContents(1, Math.Min(last, 200));
            if (s.Caption.Length > 0)
                // Beside the table: under it, a sort or a filter would take it as a row.
                sheet.Cell(1, s.Columns.Length + 2).Value = s.Caption;
        }
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }

    private static XLCellValue Cell(object? value) => value switch
    {
        null => Blank.Value,
        DateTime d => d,
        double v => v,
        int v => v,
        long v => v,
        _ => value.ToString(),
    };

    private const double Width = 842, Height = 595, Margin = 30, Line = 17;
    private static readonly XFont TitleFont = new("Arial", 16, XFontStyle.Bold);
    private static readonly XFont HeadFont = new("Arial", 11, XFontStyle.Bold);
    private static readonly XFont BoldFont = new("Arial", 8.5, XFontStyle.Bold);
    private static readonly XFont TextFont = new("Arial", 8.5, XFontStyle.Regular);
    private static readonly XFont SmallFont = new("Arial", 7, XFontStyle.Regular);
    private static readonly XBrush HeadFill = new XSolidBrush(XColor.FromArgb(0xDC, 0xE6, 0xF1));
    private static readonly XPen Grid = new(XColor.FromArgb(0xBB, 0xBB, 0xBB), 0.5);

    // Where a first drawing goes: the page and the top of its free part.
    private sealed record PdfPageArea(XGraphics G, double Top);

    // The PDF's Arial may not draw the narrow no-break space of fr-FR, nor the signs of the screen.
    private static string Plain(string text)
        => text.Replace('\u202F', ' ').Replace('\u00A0', ' ').Replace("▲", "+").Replace("▼", "-");

    private static string Said(object? value) => value switch
    {
        null => "",
        DateTime d => d.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
        IFormattable n and (double or int or long) => n.ToString("#,##0.##", Fmt.French),
        _ => value.ToString() ?? "",
    };

    private static void Text(XGraphics g, string text, XFont font, XBrush brush, double x, double top, double width, XStringFormat format, double height = Line)
    {
        text = Plain(text);
        if (g.MeasureString(text, font).Width > width)
        {
            while (text.Length > 1 && g.MeasureString(text + "…", font).Width > width)
                text = text[..^1];
            text += "…";
        }
        g.DrawString(text, font, brush, new XRect(x, top, width, height), format);
    }

    private static byte[] Pdf(string title, string header, string note, List<Section> sections, DateTime now, Func<PdfPageArea, double>? first, Action written)
    {
        var document = new PdfDocument();
        document.Info.Title = title;
        XGraphics? g = null;
        double y = 0;

        void NewPage()
        {
            g?.Dispose();
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(Width);
            page.Height = XUnit.FromPoint(Height);
            g = XGraphics.FromPdfPage(page);
            Text(g, title, TitleFont, XBrushes.Black, Margin, 20, 400, XStringFormats.TopLeft);
            Text(g, header, TextFont, XBrushes.Black, Margin, 42, Width - 2 * Margin, XStringFormats.TopLeft);
            Text(g, $"Généré le {now:dd/MM/yyyy HH:mm} · page {document.PageCount}", TextFont, XBrushes.Black, Width - Margin - 300, 24, 300, XStringFormats.TopRight);
            Text(g, note, SmallFont, XBrushes.DimGray, Margin, 55, Width - 2 * Margin, XStringFormats.TopLeft);
            y = 72;
        }

        NewPage();
        if (first != null)
            y = first(new PdfPageArea(g!, y)) + 14;
        foreach (var s in sections)
        {
            // Never wider than the page.
            var fit = Math.Min(1, (Width - 2 * Margin) / s.Columns.Sum(c => c.Width));
            var widths = s.Columns.Select(c => c.Width * fit).ToArray();
            void Head()
            {
                Text(g!, s.Title, HeadFont, XBrushes.Black, Margin, y, 500, XStringFormats.TopLeft);
                y += 18;
                Row(s.Columns.Select(c => (object?)c.Header).ToArray(), BoldFont, HeadFill);
            }
            void Row(object?[] cells, XFont font, XBrush? fill)
            {
                var x = Margin;
                for (var c = 0; c < widths.Length; c++)
                {
                    if (fill == null)
                        g!.DrawRectangle(Grid, x, y, widths[c], Line);
                    else
                        g!.DrawRectangle(Grid, fill, x, y, widths[c], Line);
                    Text(g!, Said(cells[c]), font, XBrushes.Black, x + 3, y + 3, widths[c] - 6, s.Columns[c].Right ? XStringFormats.TopRight : XStringFormats.TopLeft);
                    x += widths[c];
                }
                y += Line;
            }
            if (y + 18 + 3 * Line > Height - Margin)
                NewPage();
            Head();
            foreach (var row in s.Rows)
            {
                if (y + Line > Height - Margin)
                {
                    NewPage();
                    Head();
                }
                Row(row, TextFont, null);
                written();
            }
            if (s.Caption.Length > 0)
            {
                Text(g!, s.Caption, SmallFont, XBrushes.DimGray, Margin, y + 3, Width - 2 * Margin, XStringFormats.TopLeft);
                y += 10;
            }
            y += 14;
        }
        g?.Dispose();
        using var output = new MemoryStream();
        document.Save(output, false);
        return output.ToArray();
    }

    // ---------- the board ----------

    private static XColor Colour(PlanBlockKind kind) => kind switch
    {
        PlanBlockKind.Order => XColor.FromArgb(0xD2, 0xE3, 0xFA),
        PlanBlockKind.Maintenance => XColor.FromArgb(0xFA, 0xB2, 0x19),
        PlanBlockKind.MaintenanceDone => XColor.FromArgb(0x9F, 0xDD, 0xB6),
        PlanBlockKind.MaintenanceLate => XColor.FromArgb(0xFB, 0xD5, 0xD5),
        PlanBlockKind.PlannedStop => XColor.FromArgb(0x56, 0x5D, 0x66),
        _ => XColor.FromArgb(0xD0, 0x3B, 0x3B),
    };

    private static readonly (PlanBlockKind Kind, string Label)[] Legend =
    {
        (PlanBlockKind.Order, "Ordre de fabrication"), (PlanBlockKind.Maintenance, "Maintenance"), (PlanBlockKind.MaintenanceDone, "Maintenance réalisée"),
        (PlanBlockKind.MaintenanceLate, "Non validée"), (PlanBlockKind.PlannedStop, "Arrêt planifié"), (PlanBlockKind.Panne, "Panne"),
    };

    // The board of the screen on the first page: a row per line, the days
    // (or postes) across. Returns where it ends.
    private static double DrawBoard(PdfPageArea area, PlanBoardView view)
    {
        const double name = 110, head = 18;
        var (g, top) = (area.G, area.Top);
        var rows = view.Sectors.SelectMany(s => s.Rows).ToList();
        var height = Math.Min(27, (Height - Margin - top - head - 22) / rows.Count);
        var (left, wide) = (Margin + name, Width - 2 * Margin - name);
        var bottom = top + head + rows.Count * height;
        for (var i = 0; i < view.Columns.Count; i++)
        {
            var x = left + wide * i / view.Columns.Count;
            var width = wide / view.Columns.Count;
            g.DrawRectangle(Grid, HeadFill, x, top, width, head);
            Text(g, view.Columns[i].Name, BoldFont, XBrushes.Black, x + 2, top, width - 4, XStringFormats.Center, head);
            g.DrawLine(Grid, x, top + head, x, bottom);
        }
        for (var i = 0; i < rows.Count; i++)
        {
            var y = top + head + i * height;
            g.DrawLine(Grid, Margin, y, Width - Margin, y);
            Text(g, rows[i].MachineName, BoldFont, XBrushes.Black, Margin, y, name - 6, XStringFormats.CenterLeft, height);
            foreach (var b in rows[i].Blocks)
            {
                var (x, width) = (left + wide * b.StartFrac, Math.Max(2, wide * (b.EndFrac - b.StartFrac)));
                // As on the screen: what interrupts the line above, the orders below.
                var order = b.Kind == PlanBlockKind.Order;
                var (at0, tall) = order ? (y + height * 0.45, height * 0.5) : (y + height * 0.06, height * 0.36);
                g.DrawRectangle(new XPen(XColors.White, 0.5), new XSolidBrush(Colour(b.Kind)), x, at0, width, tall);
                var label = order && width < 62 ? b.ShortLabel : b.Label;
                if (width > (order ? 20 : 34) && label.Length > 0)
                    Text(g, label, SmallFont, b.Kind == PlanBlockKind.PlannedStop ? XBrushes.White : XBrushes.Black, x + 2, at0, width - 4, XStringFormats.CenterLeft, tall);
            }
        }
        g.DrawRectangle(Grid, Margin, top, Width - 2 * Margin, bottom - top);
        if (view.NowFrac is >= 0 and <= 1)
            g.DrawLine(new XPen(XColor.FromArgb(0xB9, 0x1C, 0x1C), 1.2), left + wide * view.NowFrac, top + head, left + wide * view.NowFrac, bottom);
        var at = Margin;
        foreach (var (kind, label) in Legend)
        {
            g.DrawRectangle(new XSolidBrush(Colour(kind)), at, bottom + 8, 9, 7);
            Text(g, label, SmallFont, XBrushes.Black, at + 12, bottom + 7, 100, XStringFormats.TopLeft);
            at += 112;
        }
        return bottom + 18;
    }
}
