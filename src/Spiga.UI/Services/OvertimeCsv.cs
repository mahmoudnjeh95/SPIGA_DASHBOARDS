using System.Text;
using Spiga.Core.Staff;

namespace Spiga.UI.Services;

// The « Heures supplémentaires » table as a file: one row per person.
public static class OvertimeCsv
{
    public static byte[] Of(IEnumerable<OvertimeRow> rows, DateTime month, int limitHours)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Heures supplémentaires, {month.ToString("MMMM yyyy", Fmt.French)}, limite {(limitHours == 0 ? "aucune" : $"{limitHours} h par personne")}");
        sb.AppendLine("Employé;Équipe;Fonction;Heures supplémentaires;Jours;Statut;Détail");
        foreach (var r in rows.OrderBy(r => r.Employee.FullName, StringComparer.CurrentCultureIgnoreCase))
            sb.AppendLine(CsvCell.Row(new[]
            {
                r.Employee.FullName, r.Posting?.Team ?? "", r.Posting is { } p ? StaffFunctions.Label(p.Function) : "",
                (r.MonthMinutes / 60.0).ToString("0.##", Fmt.French), r.Days.Count.ToString(Fmt.French), r.State.Label, r.State.Detail ?? "",
            }));
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }
}
