using System.Text;
using System.Text.Json;
using Spiga.Core.Audit;
using Spiga.Core.Plant;

namespace Spiga.UI.Services;

// The rows of the audit trail as a person reads them: the values as they were
// (a machine name typed then is not replaced by today's), and of a group of
// settings recorded whole (JSON) only what changed, in French.
public static class AuditText
{
    // « Contrôle CC01 (CC01) » for a machine; other objects under the names
    // the screens show.
    public static string Object(AuditEntry e, PlantData plant)
        => plant.NameOf(e.Target) is var name && name != e.Target ? $"{name} ({e.Target})" : plant.WithNames(e.Target);

    public static (string Before, string After) Values(AuditEntry e, PlantData plant)
    {
        // Names given to a machine: exactly what was typed.
        if (e.Action == AuditActions.MachineRenamed)
            return (e.OldValue ?? "", e.NewValue ?? "");
        if (Changed(e.OldValue, e.NewValue) is { } lines)
            return (string.Join("\n", lines.Select(l => $"{l.Label} : {l.Before}")), string.Join("\n", lines.Select(l => $"{l.Label} : {l.After}")));
        return (plant.WithNames(e.OldValue), plant.WithNames(e.NewValue));
    }

    // Null: not a pair of recorded objects.
    public static IReadOnlyList<(string Label, string Before, string After)>? Changed(string? before, string? after)
    {
        if (Flat(before) is not { } a || Flat(after) is not { } b)
            return null;
        return a.Keys.Union(b.Keys)
            .Select(k => (Label: LabelOf(k), Before: a.GetValueOrDefault(k, "—"), After: b.GetValueOrDefault(k, "—")))
            .Where(x => x.Before != x.After)
            .ToList();
    }

    private static Dictionary<string, string>? Flat(string? json)
    {
        if (json is not { Length: > 1 } || json[0] != '{')
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var values = new Dictionary<string, string>();
            Read(document.RootElement, "", values);
            return values;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Read(JsonElement e, string path, Dictionary<string, string> values)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
                Read(p.Value, path.Length == 0 ? p.Name : $"{path}.{p.Name}", values);
            return;
        }
        values[path] = e.ValueKind switch
        {
            JsonValueKind.True => "oui",
            JsonValueKind.False => "non",
            JsonValueKind.Null => "par défaut",
            JsonValueKind.Array => string.Join(", ", e.EnumerateArray().Select(x => x.ToString())),
            JsonValueKind.Number => e.GetDouble().ToString("0.##", Fmt.French),
            _ => e.ToString(),
        };
    }

    // The words of the Règles page, for the settings recorded whole.
    private static readonly Dictionary<string, string> Words = new()
    {
        ["Machines"] = "Machines", ["Personnel"] = "Personnel",
        ["Offline"] = "sans données", ["OfflineMinutes"] = "sans données, après (min)", ["Stops"] = "arrêts", ["StopMinutes"] = "arrêts, après (min)",
        ["LowTrs"] = "TRS bas", ["TrsPointsBelowTarget"] = "TRS, points sous la cible", ["TrsMinBags"] = "TRS, production minimale (sacs)",
        ["TrsMaxListed"] = "TRS, machines listées", ["WastePending"] = "déchets à valider", ["WasteReturned"] = "déchets renvoyés",
        ["ProductWasteMissing"] = "déchets produit manquants",
        ["Lateness"] = "Retards", ["Absence"] = "Absences", ["EarlyLeave"] = "Départs anticipés", ["AbsenceCodes"] = "codes d'absence comptés",
        ["Enabled"] = "activée", ["Level"] = "niveau", ["ToleranceMinutes"] = "tolérance (min)", ["Count"] = "nombre de fois", ["Window"] = "période",
        ["Unit"] = "unité de la période",
    };

    private static string LabelOf(string path) => string.Join(" › ", path.Split('.').Select(p => Words.GetValueOrDefault(p, p)));

    public static byte[] Csv(IEnumerable<AuditEntry> entries, PlantData plant)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CsvCell.Row(new[] { "Date", "Utilisateur", "Module", "Action", "Objet", "Détail", "Avant", "Après", "Poste" }));
        foreach (var e in entries)
        {
            var (before, after) = Values(e, plant);
            sb.AppendLine(CsvCell.Row(new[]
            {
                e.At.ToString("dd/MM/yyyy HH:mm:ss"), e.UserLogin, e.Module, e.Action, Object(e, plant), plant.WithNames(e.Details), before, after, e.Workstation,
            }));
        }
        // Excel reads the accents with the byte order mark.
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }
}
