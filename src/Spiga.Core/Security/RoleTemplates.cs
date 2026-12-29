namespace Spiga.Core.Security;

// Starting points offered at installation (and later, in Utilisateurs et
// rôles › Rôles › Ajouter des modèles). Optional: once created they are
// ordinary roles, renamed, changed or deleted like any other. Nothing in the
// application depends on them.
public static class RoleTemplates
{
    public const string AdminCode = "admin";

    public static Role Administrator() => new()
    {
        Code = AdminCode,
        Name = "Administrateur",
        Description = "Tous les droits. Rôle système, non modifiable.",
        IsSystem = true,
        Permissions = PermissionSet.Full(),
    };

    public sealed record Template(string Code, string Name, string Description, string[] Permissions, string[] Assignable);

    public static readonly IReadOnlyList<Template> All = WithOpening(new Template[]
    {
        new("direction", "Direction", "Consultation de toute l'usine et exports.",
            Views(Modules.VueEnsemble, Modules.Conditionnement, Modules.Rendement, Modules.Silos, Modules.Dechets, Modules.Qualite,
                  Modules.Maintenance, Modules.Energie, Modules.Rh, Modules.Objectifs, Modules.Audit)
            .Concat(Exports(Modules.VueEnsemble, Modules.Conditionnement, Modules.Rendement, Modules.Dechets, Modules.Qualite,
                            Modules.Maintenance, Modules.Energie, Modules.Rh))
            .Append(Perm.EquipesMultiples).ToArray(),
            Array.Empty<string>()),
        new("resp-production", "Responsable production", "Production, saisies et validation, objectifs ; gère les comptes chefs d'équipe et opérateurs.",
            Views(Modules.VueEnsemble, Modules.Conditionnement, Modules.Rendement, Modules.Silos, Modules.Dechets, Modules.Qualite,
                  Modules.Maintenance, Modules.Energie, Modules.Rh, Modules.Referentiels, Modules.Utilisateurs)
            .Concat(new[]
            {
                Perm.EquipesMultiples, "vue-ensemble:exporter", "conditionnement:exporter", Perm.TableauDetaille, Perm.EcranTv, Perm.NoteEcran, Perm.CibleChoisir, "rendement:exporter", "dechets:exporter",
                Perm.DechetsSaisir, Perm.DechetsProduit, Perm.DechetsAutresPostes, Perm.DechetsValider, Perm.DechetsCorriger, Perm.DechetsAutrui, Perm.DechetsTardif,
                "saisie-quantites:saisir", "saisie-quantites:valider", "objectifs:saisir", Perm.ComptesGerer, Perm.ComptesDebloquer,
                Perm.PointageVoir, Perm.PointageSaisir, Perm.PointageCorriger, Perm.PointageAnciens, Perm.HeuresSup, Perm.ReferentielsSaisir, Perm.Regles,
                Perm.View(Modules.RhNominatif), "rh-nominatif:exporter", "rh:exporter", Perm.Polyvalence,
            }).ToArray(),
            new[] { "chef-equipe", "operateur" }),
        new("chef-equipe", "Chef d'équipe", "Chef de conditionnement : suivi de son équipe, pointage, arrêts à qualifier, saisie, validation et renvoi des déchets.",
            Views(Modules.VueEnsemble, Modules.Conditionnement, Modules.Rendement, Modules.Silos, Modules.Dechets, Modules.Maintenance)
            .Concat(new[] { Perm.QualifierArrets, "maintenance:exporter", Perm.TableauDetaille, "conditionnement:exporter", Perm.CibleChoisir, Perm.DechetsSaisir, Perm.DechetsProduit, Perm.DechetsAutresPostes,
                Perm.DechetsValider, Perm.DechetsAutrui, "saisie-quantites:saisir", Perm.PointageVoir, Perm.PointageSaisir, Perm.PointageCorriger })
            .ToArray(),
            Array.Empty<string>()),
        new("operateur", "Opérateur de saisie", "Saisie du déchet emballage de ses machines, sur le poste en cours de son équipe ; ses statistiques.",
            new[] { Perm.View(Modules.Conditionnement), Perm.View(Modules.Dechets), Perm.DechetsSaisir },
            Array.Empty<string>()),
        new("resp-qualite", "Responsable qualité", "Qualité, conformité des silos.",
            Views(Modules.VueEnsemble, Modules.Qualite, Modules.Silos, Modules.Dechets, Modules.Rendement)
            .Concat(new[] { Perm.EquipesMultiples, "qualite:exporter", "silos:saisir", "silos:valider", "silos:exporter" }).ToArray(),
            Array.Empty<string>()),
        new("resp-maintenance", "Responsable maintenance", "Maintenance, arrêts et planification, objectifs maintenance.",
            Views(Modules.VueEnsemble, Modules.Conditionnement, Modules.Maintenance, Modules.Energie, Modules.Objectifs)
            .Concat(new[] { Perm.EquipesMultiples, Perm.TableauDetaille, Perm.QualifierArrets, Perm.PlanifierArrets, "maintenance:valider", "maintenance:exporter", "objectifs:saisir" }).ToArray(),
            Array.Empty<string>()),
        new("resp-rh", "Responsable RH", "Absentéisme, y compris nominatif.",
            new[] { Perm.View(Modules.VueEnsemble), Perm.EquipesMultiples, Perm.View(Modules.Rh), "rh:exporter", Perm.View(Modules.RhNominatif), "rh-nominatif:exporter",
                Perm.Polyvalence, Perm.PointageVoir, Perm.HeuresSupVoir, Perm.View(Modules.Referentiels) },
            Array.Empty<string>()),
        // Screens signed in with an account of their own (web or desktop):
        // they open their one view directly, nothing else.
        new("ecran-dashboard", "Écran tableau de bord", "Ouvre SPIGA Dashboard seul : tableau de bord, historique et arrêts de toute l'usine.",
            new[] { Perm.View(Modules.Conditionnement), Perm.TableauDetaille, Perm.OuvrirDashboard, "conditionnement:exporter", Perm.View(Modules.Maintenance) },
            Array.Empty<string>()),
        new("ecran-tv", "Écran TV", "Ouvre SPIGA TV seul : les diapositives en plein écran (périmètre : toute l'usine).",
            new[] { Perm.View(Modules.Conditionnement), Perm.TableauDetaille, Perm.EcranTv },
            Array.Empty<string>()),
    });

    // Demonstration site only, never offered on the live one: the roles of the
    // fabrication, then what the roles above receive in addition (same code).
    // Read by database/seed_application.py like the list above.
    public static readonly IReadOnlyList<Template> Demo = WithOpening(new Template[]
    {
        new("resp-fabrication", "Responsable fabrication", "Toutes les lignes et équipes de fabrication : fiches, arrêts, présences, Daily.",
            new[] { Perm.View(Modules.Fabrication), Perm.FabQualifier, Perm.FabSaisir, Perm.FabValider, Perm.FabEquipes, Perm.FabPointer, Perm.View(Modules.Pilotage), Perm.PilotageActions, Perm.PilotageObjectifs,
                Perm.View(Modules.Qualite), Perm.View(Modules.Energie) },
            new[] { "chef-fabrication", "conducteur-fabrication" }),
        new("chef-fabrication", "Chef de fabrication", "Son équipe de fabrication : présences, arrêts à qualifier, fiches à valider, tâches du poste.",
            new[] { Perm.View(Modules.Fabrication), Perm.FabQualifier, Perm.FabSaisir, Perm.FabValider, Perm.FabPointer },
            Array.Empty<string>()),
        new("conducteur-fabrication", "Chef de ligne fabrication", "Les postes de son équipe : saisie de la fiche, cause des arrêts.",
            new[] { Perm.View(Modules.Fabrication), Perm.FabQualifier, Perm.FabSaisir },
            Array.Empty<string>()),

        new("resp-conditionnement", "Responsable conditionnement", "Machines, équipes A à D, arrêts et déchets du conditionnement ; voit ce que la fabrication lui prépare, en lecture.",
            Views(Modules.VueEnsemble, Modules.Conditionnement, Modules.Rendement, Modules.Silos, Modules.Dechets, Modules.Maintenance, Modules.Rh, Modules.SemiFini)
            .Concat(new[] { Perm.EquipesMultiples, Perm.TableauDetaille, Perm.QualifierArrets, Perm.PlanifierArrets, Perm.CibleChoisir, "conditionnement:exporter", "maintenance:exporter", "dechets:exporter",
                Perm.DechetsSaisir, Perm.DechetsProduit, Perm.DechetsAutresPostes, Perm.DechetsValider, Perm.DechetsCorriger, Perm.DechetsAutrui, Perm.PointageVoir, Perm.PointageSaisir, Perm.PointageCorriger, Perm.HeuresSupVoir, Perm.Polyvalence })
            .ToArray(),
            new[] { "chef-equipe", "operateur" }),

        // The machines of the conditionnement in real time (Tableau de bord), to look at.
        new("direction", "", "", new[] { Perm.TableauDetaille, Perm.View(Modules.SemiFini), Perm.View(Modules.Fabrication), Perm.View(Modules.Pilotage), Perm.PilotageObjectifs }, Array.Empty<string>()),
        new("resp-production", "", "",
            new[] { Perm.View(Modules.SemiFini), Perm.View(Modules.Fabrication), Perm.FabQualifier, Perm.FabSaisir, Perm.FabValider, Perm.FabEquipes, Perm.FabPointer, Perm.View(Modules.Pilotage), Perm.PilotageActions, Perm.PilotageObjectifs },
            Array.Empty<string>()),
        new("resp-maintenance", "", "", new[] { Perm.View(Modules.Fabrication), Perm.FabQualifier, Perm.View(Modules.Pilotage), Perm.PilotageActions }, Array.Empty<string>()),
        new("resp-qualite", "", "", new[] { Perm.View(Modules.Fabrication), Perm.View(Modules.Pilotage) }, Array.Empty<string>()),
        new("resp-rh", "", "", new[] { Perm.View(Modules.FabPresences) }, Array.Empty<string>()),
    });

    // Every template but the screens opens the application; those with the
    // detailed dashboard open SPIGA Dashboard too.
    private static Template[] WithOpening(Template[] templates)
        => templates.Select(t => t.Code.StartsWith("ecran-", StringComparison.Ordinal) ? t : t with
        {
            Permissions = t.Permissions.Append(Perm.OuvrirApplication)
                .Concat(t.Permissions.Contains(Perm.TableauDetaille) ? new[] { Perm.OuvrirDashboard } : Array.Empty<string>())
                .ToArray(),
        }).ToArray();

    private static IEnumerable<string> Views(params string[] modules) => modules.Select(Perm.View);

    private static IEnumerable<string> Exports(params string[] modules) => modules.Select(m => m + ":exporter");
}
