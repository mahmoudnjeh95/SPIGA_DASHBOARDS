using ClosedXML.Excel;
using Spiga.UI.Services;

namespace Spiga.UI.Demo;

// The Daily as an Excel file: the sheet of the screen with its colours, the
// lines of the day, the actions. Figures are numbers, not text.
public static class DailyExcel
{
    private static readonly XLColor Head = XLColor.FromHtml("#1F4E79"), Side = XLColor.FromHtml("#DCE6F1"), Border = XLColor.FromHtml("#BFBFBF");

    public static byte[] Bytes(IReadOnlyList<DailyRow> rows, IReadOnlyList<DailyDay> shown, IReadOnlyList<DailyDay> month,
        IReadOnlyList<(string[] Text, double?[] Values)> lines, IReadOnlyList<DemoAction> actions, DateTime now)
    {
        using var book = new XLWorkbook();
        var s = book.Worksheets.Add("Daily");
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

        var l = book.Worksheets.Add("Par ligne");
        Header(l, 1, new[] { "Ligne", "Cause principale", "Tonnage (t)", "% objectif", "TRS %", "Arrêts (min)", "Humidité %", "Déchets %" });
        for (var r = 0; r < lines.Count; r++)
        {
            for (var c = 0; c < lines[r].Text.Length; c++)
                l.Cell(r + 2, c + 1).Value = lines[r].Text[c];
            for (var c = 0; c < lines[r].Values.Length; c++)
                if (lines[r].Values[c] is { } v)
                    l.Cell(r + 2, lines[r].Text.Length + c + 1).SetValue(Math.Round(v, 2)).Style.NumberFormat.Format = "#,##0.0#";
        }
        Lines(l.Range(1, 1, lines.Count + 1, 8));
        l.Column(1).Width = 26;
        l.Column(2).Width = 34;
        l.Columns(3, 8).Width = 14;
        l.SheetView.FreezeRows(1);

        var a = book.Worksheets.Add("Actions");
        Header(a, 1, new[] { "Origine", "Action", "Responsable", "Échéance", "État" });
        for (var r = 0; r < actions.Count; r++)
        {
            var x = actions[r];
            (a.Cell(r + 2, 1).Value, a.Cell(r + 2, 2).Value, a.Cell(r + 2, 3).Value) = (x.Origin, x.Text, x.Owner);
            a.Cell(r + 2, 4).SetValue(x.Due.Date).Style.DateFormat.Format = "dd/mm/yyyy";
            a.Cell(r + 2, 5).Value = x.Done ? "Faite" : x.Due.Date < now.Date ? "En retard" : "Ouverte";
        }
        Lines(a.Range(1, 1, actions.Count + 1, 5));
        a.Column(1).Width = 34;
        a.Column(2).Width = 60;
        a.Columns(3, 5).Width = 20;

        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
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
