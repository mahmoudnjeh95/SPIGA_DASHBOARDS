using Spiga.Core.Plant;
using SpigaDashboards.App.Models;

namespace Spiga.UI.Demo;

// The people of the fabrication (demonstration only): brigades of their own,
// with their own rotation. Nothing here is read from the teams, the rotation
// or the pointage of the conditionnement, and no name is real.
public static class FabTeams
{
    public static readonly IReadOnlyList<string> All = new[] { "Brigade 1", "Brigade 2", "Brigade 3", "Brigade 4" };

    private static readonly DateTime Anchor = new(2026, 11, 1);

    // Two Matin, two Après-midi, two Nuit, two days of rest; each brigade two
    // days behind the one before. Every poste has one, every day.
    public static string On(DateTime day, int shift)
    {
        var pair = (int)Math.Floor((day.Date - Anchor).TotalDays / 2);
        return All[(((shift - 1 - pair) % 4) + 4) % 4];
    }

    // The next poste the brigade works from now (the one going on included).
    public static (DateTime Day, int Shift) Next(string team, DateTime now)
    {
        for (var day = Shifts.ProductionDate(now); ; day = day.AddDays(1))
            foreach (var s in Shifts.All)
                if (On(day, s) == team && Shifts.Start(day, s).AddHours(8) > now)
                    return (day, s);
    }
}

// A cause of the fabrication. Never one of the conditionnement (StopCauses):
// a press or a dryer does not stop for the reasons of a weigher.
public sealed record FabCause(string Code, string Label, CauseFamily Family, IReadOnlyList<string> Ateliers, int Min, int Max, int Weight, bool Quick = true);

public static class FabCauses
{
    private static readonly string[] Cc = { Ateliers.Couscous }, Pates = { Ateliers.Courtes, Ateliers.Longues }, Pl = { Ateliers.Longues }, Tous = { Ateliers.Couscous, Ateliers.Courtes, Ateliers.Longues };

    // The most frequent first: the order of the buttons.
    public static readonly IReadOnlyList<FabCause> All = new FabCause[]
    {
        new("F_PATE", "Réglage pâte / hydratation", CauseFamily.Process, Tous, 6, 16, 18),
        new("F_COLMAT", "Colmatage tamis / rouleur", CauseFamily.Process, Cc, 8, 25, 14),
        new("F_CANNES", "Bourrage cannes / étendage", CauseFamily.Panne, Pl, 10, 40, 12),
        new("F_HUMID", "Humidité hors limite", CauseFamily.Process, Tous, 8, 30, 12),
        new("F_MOULE", "Changement de moule", CauseFamily.Process, Pates, 20, 45, 12),
        new("F_CALIBRE", "Changement de calibre", CauseFamily.Process, Cc, 15, 35, 10),
        new("F_ROULEUR", "Panne rouleur / plansichter", CauseFamily.Panne, Cc, 15, 50, 8),
        new("F_SECHOIR", "Panne séchoir / ventilation", CauseFamily.Panne, Tous, 20, 55, 7),
        new("F_PRESSE", "Panne presse / vis", CauseFamily.Panne, Pates, 20, 55, 7),
        new("F_SILO", "Silo semi-fini plein", CauseFamily.Organisation, Tous, 15, 45, 6),
        new("F_SEMOULE", "Manque semoule", CauseFamily.Organisation, Tous, 8, 30, 6),
        new("F_TRANSP", "Panne transport / élévateur", CauseFamily.Panne, Tous, 10, 45, 6, Quick: false),
        new("F_NETT", "Nettoyage planifié", CauseFamily.Planifie, Tous, 20, 50, 6, Quick: false),
        new("F_ELEC", "Panne électrique / automate", CauseFamily.Panne, Tous, 10, 40, 5, Quick: false),
        new("F_CUISEUR", "Panne cuiseur vapeur", CauseFamily.Panne, Cc, 20, 50, 4, Quick: false),
        new("F_UTIL", "Manque vapeur / eau / air", CauseFamily.Organisation, Tous, 10, 45, 4, Quick: false),
    };

    public static FabCause? Find(string? code) => All.FirstOrDefault(c => c.Code == code);
    public static string Label(string? code) => Find(code)?.Label ?? code ?? "";
    public static IEnumerable<FabCause> For(string atelier) => All.Where(c => c.Ateliers.Contains(atelier));
}

public enum FabPresence { Present, Retard, Absent, Conge }

public sealed record FabPerson(string Matricule, string Name, string Function, string Atelier, string Team);

// Replacement: who holds the post of somebody away, always from the fabrication.
public sealed record FabAttendance(FabPerson Person, FabPresence State, int LateMinutes, FabPerson? Replacement, string? EnteredBy)
{
    public bool Working => State is FabPresence.Present or FabPresence.Retard;
}

public static class FabPeople
{
    public const string Plant = "Tous ateliers";

    private static readonly (string Function, string Atelier)[] Posts =
    {
        ("Chef de fabrication", Plant), ("Chef de ligne", Ateliers.Couscous), ("Chef de ligne", Ateliers.Courtes), ("Chef de ligne", Ateliers.Longues),
        ("Conducteur rouleur-cuiseur", Ateliers.Couscous), ("Conducteur rouleur-cuiseur", Ateliers.Couscous),
        ("Conducteur presse", Ateliers.Courtes), ("Conducteur presse", Ateliers.Longues),
        ("Séchoiriste", Ateliers.Couscous), ("Séchoiriste", Ateliers.Courtes), ("Séchoiriste", Ateliers.Longues),
        ("Silotier", Plant), ("Contrôleur process", Plant),
    };

    // Numbered, not named: nobody of the plant may think it is about them.
    public static readonly IReadOnlyList<FabPerson> All = FabTeams.All
        .SelectMany((team, t) => Posts.Select((p, i) => new FabPerson($"F-{t + 1}{i + 1:00}", $"Agent F-{t + 1}{i + 1:00}", p.Function, p.Atelier, team))).ToList();

    public static IReadOnlyList<FabPerson> Of(string team) => All.Where(p => p.Team == team).ToList();
}

// What the chef de fabrication does on every poste. Auto: ticked by the
// application itself, from what was entered on the other screens.
public sealed record FabTask(string Key, string When, string Text, string? Route = null, bool Auto = false);

public static class FabTasks
{
    public static readonly IReadOnlyList<FabTask> All = new FabTask[]
    {
        new("releve", "Début", "Relève : lignes, arrêts ouverts, niveau des silos"),
        new("presence", "Début", "Pointer la brigade et placer les remplaçants", "fabrication/presences", true),
        new("of", "Début", "Vérifier l'OF, le produit, le moule ou le calibre"),
        new("silos", "Début", "Vérifier la semoule et la place dans les silos semi-fini"),
        new("humidite", "Pendant", "Contrôler l'humidité en sortie de séchoir chaque heure"),
        new("causes", "Pendant", "Donner une cause à chaque arrêt", "fabrication/arrets", true),
        new("dechets", "Fin", "Peser les déchets, séparer le rebroyage"),
        new("fiche", "Fin", "Envoyer les fiches du dernier poste terminé", "fabrication/fiche", true),
    };
}
