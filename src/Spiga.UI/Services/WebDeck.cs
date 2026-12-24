using SpigaDashboards.App.Models;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.UI.Services;

// The web dashboard's deck, organised by production line (Paramètres >
// Lignes): each line's overview followed by its machines, then a synthesis
// per line and the plant view. The kiosk keeps its own deck (SlideDeck), by
// sector, and its own saved order (AppSettings.Slides / WebSlides).

// A line's overview: its figures, the live state of each machine and the
// machine x team table. Machines = those the filters keep; Planned = its
// machines not connected yet, only when the whole line is shown.
public sealed record LineSlideDescriptor(string Line, IReadOnlyList<string> MachineIds, IReadOnlyList<string> Planned) : SlideDescriptor
{
    public override string Key => $"ligne:{Line}";
}

// The synthesis of one line (month, 3 months, year).
public sealed record LineSynthesisSlideDescriptor(string Line, IReadOnlyList<string> MachineIds, IReadOnlyList<string> Planned) : SlideDescriptor
{
    public override string Key => $"synthese-ligne:{Line}";
}

// État des machines: the live state of every machine shown, grouped by
// line, on one screen. Always the deck's first slide.
public sealed record StatusSlideDescriptor(IReadOnlyList<string> MachineIds) : SlideDescriptor
{
    public const string SlideKey = "etat";
    public override string Key => SlideKey;
}

// Every line side by side, over the top-bar period.
public sealed record PlantSlideDescriptor(IReadOnlyList<string> Lines) : SlideDescriptor
{
    public override string Key => "usine";
}

// Cumul usine: the same as the Vue usine over the month in progress.
public sealed record PlantMonthSlideDescriptor(IReadOnlyList<string> Lines) : SlideDescriptor
{
    public override string Key => "usine-mois";
}

// The document of the screens (consignes, instructions, document qualité):
// a PDF (page 1), an image or a text, full screen (ScreenDocumentService).
public sealed record DocumentSlideDescriptor : SlideDescriptor
{
    public const string SlideKey = "document";
    public override string Key => SlideKey;
}

public static class WebDeck
{
    // One colour per line, in line order: none of them green, orange or red,
    // which mean good / watch / bad everywhere on the slides.
    private static readonly string[] Palette = { "#2563EB", "#0D9488", "#9333EA", "#DB2777", "#475569", "#0891B2", "#4F46E5", "#A21CAF" };

    public static string ColorOf(IReadOnlyList<DashboardLine> lines, string line)
    {
        var index = lines.ToList().FindIndex(l => l.Name == line);
        return ColorAt(index < 0 ? lines.Count : index);
    }

    // The colour of the line at this place in Paramètres > Lignes.
    public static string ColorAt(int index) => Palette[index % Palette.Length];

    public static DashboardLine? LineOf(IReadOnlyList<DashboardLine> lines, string machineId)
        => lines.FirstOrDefault(l => l.MachineIds.Contains(machineId, StringComparer.OrdinalIgnoreCase));

    // The default order. `all` = every machine the account sees, `shown` =
    // those the filters keep: a line's planned machines only come with the
    // whole line. Machines in no line come after the lines, by sector.
    // document: the imported document's slide, after the machines (as on the kiosk).
    // selection: `all` is the account's « Mes machines », not every machine
    // it may see: a line none of them is in stays out, planned machines too.
    public static List<SlideDescriptor> Default(IReadOnlyList<Machine> all, IReadOnlyList<Machine> shown, IReadOnlyList<DashboardLine> lines,
        bool document = false, bool selection = false)
    {
        var shownIds = shown.Select(m => m.MachineId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allIds = all.Select(m => m.MachineId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = lines.Select(line =>
        {
            var known = line.MachineIds.Where(allIds.Contains).ToList();
            var ids = known.Where(shownIds.Contains).ToList();
            // A line with nothing shown keeps nothing, planned machines included.
            var whole = ids.Count == known.Count && (ids.Count > 0 || shown.Count == all.Count && !selection);
            return (Line: line, Ids: ids, Planned: whole ? line.PlannedMachines : (IReadOnlyList<string>)Array.Empty<string>());
        }).ToList();

        var slides = new List<SlideDescriptor>();
        if (shown.Count > 0)
            slides.Add(new StatusSlideDescriptor(shown.Select(m => m.MachineId).ToList()));
        foreach (var (line, ids, planned) in parts)
        {
            if (ids.Count == 0 && planned.Count == 0)
                continue;
            slides.Add(new LineSlideDescriptor(line.Name, ids, planned));
            slides.AddRange(ids.Select(id => new MachineSlideDescriptor(line.Sector, id)));
        }

        var inLines = lines.SelectMany(l => l.MachineIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in shown.Where(m => !inLines.Contains(m.MachineId))
                     .OrderBy(m => Array.IndexOf(SlideDeck.SectorOrder, m.Sector) is var i && i < 0 ? int.MaxValue : i).ThenBy(m => m.MachineId))
            slides.Add(new MachineSlideDescriptor(machine.Sector, machine.MachineId));

        if (document)
            slides.Add(new DocumentSlideDescriptor());

        foreach (var (line, ids, planned) in parts.Where(p => p.Ids.Count > 0))
            slides.Add(new LineSynthesisSlideDescriptor(line.Name, ids, planned));

        var producing = parts.Where(p => p.Ids.Count > 0).Select(p => p.Line.Name).ToList();
        if (producing.Count >= 2)
        {
            slides.Add(new PlantSlideDescriptor(producing));
            slides.Add(new PlantMonthSlideDescriptor(producing));
        }
        return slides;
    }

    // The saved order applied (SlideDeck.Arrange), the État des machines
    // slide put back in first place whatever the order saved.
    public static List<SlideDescriptor> Arrange(List<SlideDescriptor> defaults, IReadOnlyList<SlideSetting> saved)
    {
        var slides = SlideDeck.Arrange(defaults, saved);
        var status = slides.FindIndex(s => s is StatusSlideDescriptor);
        if (status > 0)
        {
            var slide = slides[status];
            slides.RemoveAt(status);
            slides.Insert(0, slide);
        }
        return slides;
    }

    // Name of a slide (deck bar, dots, Paramètres). selection: the account
    // shows some machines only (« Mes machines »): no « usine » then.
    public static string Label(SlideDescriptor slide, Func<string, string> machineName, IReadOnlyList<DashboardLine> lines, bool selection = false) => slide switch
    {
        PlantSlideDescriptor when selection => "Vue sélection - machines choisies",
        PlantMonthSlideDescriptor when selection => "Cumul sélection - mois en cours",
        StatusSlideDescriptor => "État des machines - toutes les lignes",
        LineSlideDescriptor l => $"{DashboardLine.LabelOf(l.Line)} - Vue d'ensemble",
        LineSynthesisSlideDescriptor s => $"Synthèse - {DashboardLine.LabelOf(s.Line)}",
        PlantSlideDescriptor => "Vue usine - toutes les lignes",
        PlantMonthSlideDescriptor => "Cumul usine - mois en cours",
        DocumentSlideDescriptor => "Document externe (PDF, image ou texte)",
        MachineSlideDescriptor m when LineOf(lines, m.MachineId) is { } line => $"Machine - {machineName(m.MachineId)} ({line.Label})",
        MachineSlideDescriptor m => $"Machine - {machineName(m.MachineId)} ({Machine.SectorLabel(m.Sector)})",
        _ => slide.Key,
    };

    // Lines as typed in Paramètres > Lignes: names unique and filled in, a
    // known sector, every machine in one line only, and every machine id
    // newly typed known to the database. An id already saved stays even if
    // its machine is gone from the database (it just isn't shown), so a
    // machine taken out never blocks saving the other settings. Returns the
    // lines, or the first problem; refuse is told of every problem, with the
    // row and the name of its field.
    public static (List<DashboardLine>? Lines, string? Problem) Parse(IEnumerable<LineRow> rows, IReadOnlyCollection<string> machineIds,
        IReadOnlyCollection<string>? savedIds = null, Action<LineRow, string, string>? refuse = null)
    {
        var allowed = machineIds.Concat(savedIds ?? Array.Empty<string>()).ToList();
        var lines = new List<DashboardLine>();
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? first = null;
        foreach (var row in rows)
        {
            void Wrong(string field, string problem)
            {
                first ??= problem;
                refuse?.Invoke(row, field, problem);
            }

            var name = row.Name.Trim();
            var ids = Split(row.Machines);
            var planned = Split(row.Planned);
            if (name.Length == 0)
            {
                if (ids.Count == 0 && planned.Count == 0)
                    continue;
                Wrong(nameof(row.Name), "Une ligne n'a pas de nom.");
            }
            else if (name.Length > 20)
                Wrong(nameof(row.Name), $"Le nom « {name} » est trop long (20 caractères au plus).");
            else if (lines.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                Wrong(nameof(row.Name), $"Deux lignes s'appellent « {name} ».");
            if (!SlideDeck.SectorOrder.Contains(row.Sector))
                Wrong(nameof(row.Sector), $"Choisissez le secteur de la ligne {name}.");
            var known = new List<string>();
            foreach (var id in ids)
            {
                var match = allowed.FirstOrDefault(m => string.Equals(m, id, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    Wrong(nameof(row.Machines), $"Ligne {name} : la machine « {id} » n'existe pas dans la base. Une machine pas encore raccordée va dans « En préparation ».");
                else if (taken.TryGetValue(match, out var other))
                    Wrong(nameof(row.Machines), $"La machine {match} est dans deux lignes ({other} et {name}).");
                else
                {
                    taken[match] = name;
                    known.Add(match);
                }
            }
            lines.Add(new DashboardLine { Name = name, Sector = row.Sector, MachineIds = known, PlannedMachines = planned });
        }
        return first == null ? (lines, null) : (null, first);
    }

    // "CC03, CC04" / "CC03;CC04" / one per line; duplicates dropped.
    public static List<string> Split(string text)
        => text.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

// One line of Paramètres > Lignes, as typed.
public sealed class LineRow
{
    public string Name { get; set; } = "";
    public string Sector { get; set; } = "";
    public string Machines { get; set; } = "";
    public string Planned { get; set; } = "";

    public static LineRow Of(DashboardLine line) => new()
    {
        Name = line.Name,
        Sector = line.Sector,
        Machines = string.Join(", ", line.MachineIds),
        Planned = string.Join(", ", line.PlannedMachines),
    };
}
