using ClosedXML.Excel;
using Spiga.UI.Services;

namespace Spiga.UI.Demo;

// The Daily as an Excel file: the tabs of the screen with their colours. Figures are numbers, not text.
public static class DailyExcel
{
    private static readonly XLColor Head = XLColor.FromHtml("#1F4E79"), Side = XLColor.FromHtml("#DCE6F1"), Border = XLColor.FromHtml("#BFBFBF");

    public static byte[] Bytes(IReadOnlyList<DailyRow> rows, IReadOnlyList<DailyDay> shown, IReadOnlyList<DailyDay> month,
        DailyReview review, IReadOnlyList<DemoAction> actions, DateTime now)
    {
        using var book = new XLWorkbook();
        Decide(book, review, month[^1].Date, now);
        foreach (var (name, parts) in new[] { ("Hier", new[] { "Hier", "Moyens" }), ("Demain", new[] { "Charge", "Programme", "Arrêts prévus", "Export" }), ("Mois", new[] { "Rythme", "Fin de mois", "7 jours" }) })
            Tables(book.Worksheets.Add(name), parts.Select(review.Table));
        var s = book.Worksheets.Add("Historique");
        var day = month[^1].Date;
        s.Cell(1, 1).Value = "Daily du " + day.ToString("dddd d MMMM yyyy", Fmt.French);
        s.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16);
        s.Cell(2, 1).Value = $"Données simulées du site de démonstration · généré le {now:dd/MM/yyyy HH:mm}";
        var last = 4 + shown.Count + 1;
        Header(s, 4, new[] { "Domaine", "Indicateur", "Unité", "Objectif" }.Concat(shown.Select(d => d.Date.ToString("ddd dd/MM", Fmt.French))).Append("Mois").ToArray());
        for (var r = 0; r < rows.Count; r++)
        {
            var (row, at) = (rows[r], r + 5);
            (s.Cell(at, 1).Value, s.Cell(at, 2).Value, s.Cell(at, 3).Value, s.Cell(at, 4).Value) = (row.Group, row.Name, row.Unit, row.Target);
            for (var c = 0; c < shown.Count; c++)
                Put(s.Cell(at, 5 + c), row, row.Of(new[] { shown[c] }), 1);
            Put(s.Cell(at, last), row, row.Of(month), month.Count);
            s.Cell(at, last).Style.Font.SetBold();
        }
        foreach (var g in rows.Select((x, i) => (x.Group, At: i + 5)).GroupBy(x => x.Group))
        {
            var range = s.Range(g.First().At, 1, g.Last().At, 1).Merge();
            range.Style.Font.SetBold().Fill.SetBackgroundColor(Side).Alignment.SetVertical(XLAlignmentVerticalValues.Center).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
        }
        Lines(s.Range(4, 1, rows.Count + 4, last));
        s.Range(5, 3, rows.Count + 4, 4).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
        s.Column(1).Width = 14;
        s.Column(2).Width = 27;
        s.Columns(3, 4).Width = 11;
        s.Columns(5, last).Width = 10.5;
        s.SheetView.Freeze(4, 4);
        s.PageSetup.SetPageOrientation(XLPageOrientation.Landscape).FitToPages(1, 1);

        var a = book.Worksheets.Add("Actions");
        Header(a, 1, new[] { "Origine", "Action", "Responsable", "Échéance", "État" });
        for (var r = 0; r < actions.Count; r++)
        {
            var x = actions[r];
            (a.Cell(r + 2, 1).Value, a.Cell(r + 2, 2).Value, a.Cell(r + 2, 3).Value) = (x.Origin, x.Text, x.Owner);
            a.Cell(r + 2, 4).SetValue(x.Due.Date).Style.DateFormat.Format = "dd/mm/yyyy";
            a.Cell(r + 2, 5).Value = x.Done ? "Réalisée" : x.Due.Date < now.Date ? "En retard" : "Ouverte";
        }
        Lines(a.Range(1, 1, actions.Count + 1, 5));
        a.Column(1).Width = 34;
        a.Column(2).Width = 60;
        a.Columns(3, 5).Width = 20;

        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }

    private static void Decide(XLWorkbook book, DailyReview review, DateTime day, DateTime now)
    {
        var s = book.Worksheets.Add("Décider");
        s.Cell(1, 1).Value = "Daily du " + day.ToString("dddd d MMMM yyyy", Fmt.French);
        s.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16);
        s.Cell(2, 1).Value = $"Données simulées du site de démonstration · généré le {now:dd/MM/yyyy HH:mm}";
        s.Cell(3, 1).Value = review.Headline;
        s.Cell(3, 1).Style.Font.SetBold();
        Header(s, 5, review.Lights.Select(l => l.Name).ToArray());
        for (var i = 0; i < review.Lights.Count; i++)
        {
            (s.Cell(6, i + 1).Value, s.Cell(7, i + 1).Value) = (review.Lights[i].Word, review.Lights[i].Detail);
            Fill(s.Cell(6, i + 1), review.Lights[i].Css);
        }
        s.Range(6, 1, 7, 5).Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center).Alignment.SetWrapText();
        Lines(s.Range(5, 1, 7, 5));
        Header(s, 9, new[] { "Indicateur", "Valeur", "Statut", "Décision attendue", "Pilote", "Échéance" });
        for (var r = 0; r < review.Decisions.Count; r++)
        {
            var (d, at) = (review.Decisions[r], r + 10);
            (s.Cell(at, 1).Value, s.Cell(at, 2).Value, s.Cell(at, 3).Value, s.Cell(at, 4).Value, s.Cell(at, 5).Value, s.Cell(at, 6).Value) = (d.Indicator, d.Value, Pilotage.Word(d.Level), d.Decision, d.Owner, d.Due);
            Fill(s.Cell(at, 3), Pilotage.Class(d.Level));
        }
        var whole = s.Range(9, 1, review.Decisions.Count + 9, 6);
        whole.Style.Alignment.SetWrapText().Alignment.SetVertical(XLAlignmentVerticalValues.Center);
        Lines(whole);
        s.Columns(1, 5).Width = 32;
        s.Column(4).Width = 46;
        s.Column(6).Width = 20;
        s.PageSetup.SetPageOrientation(XLPageOrientation.Landscape).FitToPages(1, 1);
    }

    private static void Tables(IXLWorksheet s, IEnumerable<DailyTable> tables)
    {
        var at = 1;
        foreach (var t in tables)
        {
            s.Cell(at, 1).Value = t.Title;
            s.Cell(at++, 1).Style.Font.SetBold().Font.SetFontSize(13);
            Header(s, at, t.Heads.ToArray());
            s.Range(at, 1, at, t.Heads.Count).Style.Alignment.SetWrapText().Alignment.SetVertical(XLAlignmentVerticalValues.Center);
            s.Row(at).Height = 32;
            var first = at;
            foreach (var row in t.Rows)
            {
                at++;
                for (var c = 0; c < row.Count; c++)
                {
                    var cell = s.Cell(at, c + 1);
                    if (row[c].Value is { } v)
                        cell.SetValue(Math.Round(v, row[c].Decimals)).Style.NumberFormat.Format = row[c].Decimals == 0 ? "#,##0" : "#,##0." + new string('0', row[c].Decimals);
                    else
                        cell.Value = row[c].Text;
                    Fill(cell, row[c].Css.Split(' ')[^1]);
                }
            }
            if (t.Total)
                s.Range(at, 1, at, t.Heads.Count).Style.Font.SetBold();
            Lines(s.Range(first, 1, at, t.Heads.Count));
            if (t.Note.Length > 0)
                s.Cell(++at, 1).SetValue(t.Note).Style.Font.SetItalic();
            at += 2;
        }
        s.Column(1).Width = 20;
        s.Columns(2, 14).Width = 15;
        s.PageSetup.SetPageOrientation(XLPageOrientation.Landscape).FitToPages(1, 1);
    }

    private static void Fill(IXLCell cell, string css)
    {
        if (css switch { "bad" => "#F8CBAD", "warn" => "#FFE699", "ok" => "#E2EFDA", _ => null } is { } color)
            cell.Style.Fill.SetBackgroundColor(XLColor.FromHtml(color));
    }

    private static void Put(IXLCell cell, DailyRow row, double? value, int days)
    {
        if (value is not { } v)
            return;
        cell.Value = Math.Round(v, row.Decimals);
        cell.Style.NumberFormat.Format = row.Decimals == 0 ? "#,##0" : "#,##0." + new string('0', row.Decimals);
        if (row.Level(v, days) is { } level)
            cell.Style.Fill.SetBackgroundColor(XLColor.FromHtml(level switch { PilotLevel.Rouge => "#F8CBAD", PilotLevel.Orange => "#FFE699", _ => "#E2EFDA" }));
    }

    private static void Header(IXLWorksheet s, int at, string[] names)
    {
        for (var c = 0; c < names.Length; c++)
            s.Cell(at, c + 1).Value = names[c];
        s.Range(at, 1, at, names.Length).Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(Head)
            .Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
    }

    private static void Lines(IXLRange range)
        => range.Style.Border.SetInsideBorder(XLBorderStyleValues.Thin).Border.SetInsideBorderColor(Border)
            .Border.SetOutsideBorder(XLBorderStyleValues.Thin).Border.SetOutsideBorderColor(Border);
}
