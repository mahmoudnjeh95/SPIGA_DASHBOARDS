namespace Spiga.Core.Security;

// One right a role can hold: "<module>:<name>". Every permission of a module
// implies its "voir" (seeing the module); removing "voir" removes the
// module's other permissions.
public sealed record PermissionDef(string Key, string Module, string Label, string Description)
{
    public bool IsView => Key.EndsWith(":voir", StringComparison.Ordinal);
}

// The permissions named in the code, for the checks of the services.
public static class Perm
{
    public const string DechetsSaisir = "saisie-dechets:saisir";
    public const string DechetsValider = "saisie-dechets:valider";
    public const string DechetsCorriger = "saisie-dechets:corriger";
    public const string DechetsTardif = "saisie-dechets:tardive";
    public const string DechetsAutrui = "saisie-dechets:autrui";
    public const string DechetsProduit = "saisie-dechets:produit";
    public const string DechetsAutresPostes = "saisie-dechets:autres-postes";

    public const string ComptesGerer = "utilisateurs:comptes";
    public const string ComptesDebloquer = "utilisateurs:deblocage";
    public const string RolesGerer = "utilisateurs:roles";
    public const string SecuriteGerer = "utilisateurs:securite";
    public const string PlateformesGerer = "utilisateurs:plateformes";

    public const string TableauDetaille = "conditionnement:tableau";
    public const string EcranTv = "conditionnement:tv";

    // What the account opens after sign-in (ModeChooser): the application,
    // SPIGA Dashboard, SPIGA TV (EcranTv). One only: it opens directly.
    public const string OuvrirApplication = "application:voir";
    public const string OuvrirDashboard = "conditionnement:dashboard";
    // The note shown on every screen of the site: over the whole plant.
    public const string NoteEcran = "conditionnement:note";
    // Choosing which accepted target a machine is really on (« Cibles à vérifier »).
    // Adding a target to the list is ParametresPoste.
    public const string CibleChoisir = "conditionnement:cible";
    public const string ParametresPoste = "parametres:administrer";

    // Pointage (attendance sheets of the packaging service).
    public const string PointageVoir = "pointage:voir";
    public const string PointageSaisir = "pointage:saisir";
    public const string PointageCorriger = "pointage:corriger";
    public const string PointageAnciens = "pointage:anciens";
    // Heures supplémentaires: interdire, limite mensuelle, statistiques.
    public const string HeuresSup = "pointage:heures-sup";
    // The same screen, read only (HeuresSup opens it too).
    public const string HeuresSupVoir = "pointage:heures-sup-voir";
    public const string ReferentielsSaisir = "referentiels:saisir";
    public const string Polyvalence = "rh-nominatif:polyvalence";

    // Qualification des arrêts, apart from the planning board (PlanifierArrets):
    // a chef d'équipe gives a cause to the stops of the own team and plans nothing.
    public const string QualifierArrets = "maintenance:qualifier";
    public const string PlanifierArrets = "maintenance:saisir";

    // Responsables: cover several teams (or all). Without it an account is
    // bound to one team and sees the postes of that team only.
    public const string EquipesMultiples = "vue-ensemble:equipes";

    // The rules of « À traiter » (machines, personnel) and of the permutation.
    public const string Regles = "vue-ensemble:regles";

    // Fabrication and pilotage (demonstration site only).
    public const string FabQualifier = "fabrication:qualifier";
    public const string FabSaisir = "fabrication:saisir";
    public const string FabValider = "fabrication:valider";
    public const string FabEquipes = "fabrication:equipes";
    public const string FabPointer = "fab-presences:saisir";
    public const string PilotageActions = "pilotage:actions";
    public const string PilotageObjectifs = "pilotage:objectifs";

    public static string View(string module) => module + ":voir";
}

// Every permission of the application, by module. Adding a feature = adding
// its permission here; roles are then built from these in the application,
// by the administrators, without code.
public static class PermissionCatalog
{
    public static readonly IReadOnlyList<PermissionDef> All = Build();

    private static readonly Dictionary<string, PermissionDef> ByKey = All.ToDictionary(p => p.Key);

    public static PermissionDef? Find(string key) => ByKey.GetValueOrDefault(key);

    public static IEnumerable<PermissionDef> ForModule(string module) => All.Where(p => p.Module == module);

    // The permission behind a usual verb, or null when the module has no such verb.
    public static string? Key(string module, AppAction action)
    {
        var key = $"{module}:{AppActions.Verb(action)}";
        return ByKey.ContainsKey(key) ? key : null;
    }

    public static string Label(string key)
    {
        var def = Find(key);
        if (def == null)
            return key;
        return $"{ModuleCatalog.Find(def.Module)?.Label ?? def.Module} › {def.Label}";
    }

    private static List<PermissionDef> Build()
    {
        var list = new List<PermissionDef>();
        void Add(string module, string name, string label, string description = "")
            => list.Add(new PermissionDef($"{module}:{name}", module, label, description));
        void View(string module, string label = "Consulter") => Add(module, "voir", label);
        void Export(string module) => Add(module, "exporter", "Exporter", "Excel / PDF");

        View(Modules.Application, "Ouvrir SPIGA Suivi Production (application complète)");

        View(Modules.VueEnsemble); Export(Modules.VueEnsemble);
        Add(Modules.VueEnsemble, "equipes", "Couvrir plusieurs équipes",
            "Responsables. Sans ce droit, le compte est rattaché à une seule équipe et ne voit que ses postes");
        Add(Modules.VueEnsemble, "regles", "Paramétrer « À traiter » et la permutation",
            "Seuils des alertes machines (arrêt, déconnexion, TRS) et personnel (retards, absences, départs), règle de permutation du pointage");

        View(Modules.Conditionnement); Export(Modules.Conditionnement);
        Add(Modules.Conditionnement, "tableau", "Tableau de bord détaillé", "Diapositives, historique, synthèse secteur (application poste)");
        Add(Modules.Conditionnement, "dashboard", "Ouvrir SPIGA Dashboard",
            "Le tableau de bord seul, avec historique et arrêts ; avec « Tableau de bord détaillé »");
        Add(Modules.Conditionnement, "tv", "Ouvrir SPIGA TV (écran TV)", "Les diapositives seules, plein écran ; avec « Tableau de bord détaillé », sur toute l'usine");
        Add(Modules.Conditionnement, "note", "Modifier la note de l'écran", "Bandeau affiché sur tous les écrans du site : sur toute l'usine");

        Add(Modules.Conditionnement, "cible", "Choisir la bonne cible d'une machine",
            "Quand la cible reçue n'est pas dans Paramètres › Cadences, ou ne correspond pas au poids des paquets : choisir parmi les cibles acceptées. En ajouter une demande « Modifier les paramètres du poste »");

        View(Modules.Rendement); Export(Modules.Rendement);

        View(Modules.Silos);
        Add(Modules.Silos, "saisir", "Mettre à jour niveau et produit", "Saisie manuelle quand la donnée n'est pas automatique");
        Add(Modules.Silos, "valider", "Déclarer la conformité", "Conforme / non conforme / en attente");
        Export(Modules.Silos);

        View(Modules.Dechets); Export(Modules.Dechets);
        View(Modules.Qualite); Export(Modules.Qualite);

        View(Modules.Maintenance);
        Add(Modules.Maintenance, "qualifier", "Qualifier les arrêts", "Donner leur cause aux arrêts et déclarer une panne ; un compte rattaché à une équipe : ses postes seulement");
        Add(Modules.Maintenance, "saisir", "Planifier les arrêts et la maintenance", "Planification, règles de maintenance préventive");
        Add(Modules.Maintenance, "valider", "Valider les interventions");
        Export(Modules.Maintenance);

        View(Modules.Energie); Export(Modules.Energie);

        View(Modules.Rh, "Taux d'absence par équipe"); Export(Modules.Rh);
        View(Modules.RhNominatif, "Taux d'absence par ouvrier"); Export(Modules.RhNominatif);
        Add(Modules.RhNominatif, "polyvalence", "Polyvalence (remplacements)",
            "Postes tenus en remplacement par chaque employé et résultat de la machine : aide aux décisions de promotion");

        View(Modules.Pointage, "Consulter les feuilles de pointage");
        Add(Modules.Pointage, "saisir", "Pointer son équipe", "Feuille du poste de son équipe, d'hier ou d'aujourd'hui");
        Add(Modules.Pointage, "corriger", "Corriger un pointage validé", "Avec un motif, gardé dans l'historique de la feuille");
        Add(Modules.Pointage, "anciens", "Pointer et corriger avant hier", "Sans ce droit : uniquement les postes d'hier et d'aujourd'hui");
        Add(Modules.Pointage, "heures-sup-voir", "Consulter les heures supplémentaires",
            "Heures par personne, limite, interdictions et dérogations, sans rien changer ; avec « Consulter les feuilles de pointage »");
        Add(Modules.Pointage, "heures-sup", "Gérer les heures supplémentaires",
            "Chef de production : interdire des personnes, fixer la limite mensuelle par personne, statistiques par personne");

        View(Modules.SaisieDechets, "Consulter les saisies");
        Add(Modules.SaisieDechets, "saisir", "Saisir les déchets emballage", "Par machine ; créer, modifier et soumettre à nouveau ses brouillons");
        Add(Modules.SaisieDechets, "produit", "Saisir les déchets produit", "Par secteur ; le périmètre doit couvrir toutes les machines du secteur");
        Add(Modules.SaisieDechets, "autres-postes", "Saisir pour un autre poste",
            "Sans ce droit : uniquement le poste en cours de son équipe (ou son dernier poste)");
        Add(Modules.SaisieDechets, "valider", "Valider ou renvoyer les saisies d'autrui", "Renvoyer = retourner à l'auteur avec un commentaire");
        Add(Modules.SaisieDechets, "corriger", "Corriger ou annuler une saisie validée", "Avec un motif, gardé dans l'historique de la saisie");
        Add(Modules.SaisieDechets, "autrui", "Modifier ou supprimer le brouillon d'un autre");
        Add(Modules.SaisieDechets, "tardive", "Saisir au-delà de 7 jours");

        View(Modules.SaisieQuantites, "Consulter les saisies");
        Add(Modules.SaisieQuantites, "saisir", "Saisir");
        Add(Modules.SaisieQuantites, "valider", "Valider les saisies d'autrui");

        View(Modules.Objectifs); Add(Modules.Objectifs, "saisir", "Modifier les objectifs");
        View(Modules.Referentiels); Add(Modules.Referentiels, "saisir", "Modifier les référentiels");

        View(Modules.Utilisateurs, "Consulter comptes et rôles");
        Add(Modules.Utilisateurs, "comptes", "Créer et modifier des comptes", "Limité aux rôles attribuables et à son propre périmètre, sauf avec « Gérer les rôles »");
        Add(Modules.Utilisateurs, "deblocage", "Débloquer, réinitialiser un mot de passe");
        Add(Modules.Utilisateurs, "roles", "Gérer les rôles", "Créer, modifier, supprimer des rôles ; attribuer tout rôle");
        Add(Modules.Utilisateurs, "plateformes", "Gérer les plateformes", "Créer, modifier, supprimer les plateformes (groupes de machines) sur lesquelles les rôles sont donnés");
        Add(Modules.Utilisateurs, "securite", "Modifier les règles de sécurité");

        View(Modules.Sources); Add(Modules.Sources, "administrer", "Configurer les connexions");
        View(Modules.Audit); Export(Modules.Audit);
        View(Modules.Parametres); Add(Modules.Parametres, "administrer", "Modifier les paramètres du poste", "Connexion base, écran TV, cadences");

        View(Modules.Fabrication, "Consulter lignes, arrêts et fiches");
        Add(Modules.Fabrication, "qualifier", "Donner la cause des arrêts de fabrication", "Un compte rattaché à une équipe : ses postes seulement");
        Add(Modules.Fabrication, "saisir", "Saisir la fiche de fabrication", "Tonnage, humidité, déchets ; liste des tâches du poste");
        Add(Modules.Fabrication, "valider", "Valider les fiches d'autrui", "Jamais sa propre saisie");
        Add(Modules.Fabrication, "equipes", "Couvrir plusieurs équipes", "Responsable de fabrication");
        View(Modules.FabPresences, "Consulter les présences de fabrication");
        Add(Modules.FabPresences, "saisir", "Pointer son équipe de fabrication", "Sans lien avec le pointage du conditionnement");
        View(Modules.SemiFini, "Voir ce que la fabrication prépare");
        View(Modules.Pilotage, "Les deux ateliers et le Daily");
        Add(Modules.Pilotage, "actions", "Créer et clore les actions du Daily");
        Add(Modules.Pilotage, "objectifs", "Objectif du mois, OF et commandes");
        return list;
    }
}
