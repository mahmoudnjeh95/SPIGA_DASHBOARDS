using Spiga.Core.Security;

namespace Spiga.UI.Services;

// The demonstration site (section Spiga:Demo of the web host): simulated
// data, a badge on every screen and the preview screens of the next phase.
// False on the live site and in the Windows application.
public sealed record DemoMode(bool Enabled)
{
    // The accounts offered at sign-in, all with the password of the demo data
    // (database/seed_application.py). They exist in the demonstration only.
    public const string Password = "Admin2026secure";

    // One account by role, by atelier. The chefs are the ones on duty: another
    // team's would open « Mon poste » on nothing. packing: the
    // team of the conditionnement ("Equipe B"); making: the one of the fabrication.
    public static IReadOnlyList<(string Group, string Login, string Label)> Accounts(string packing, string making)
    {
        static char Letter(string team) => team.Length > 0 && char.ToUpperInvariant(team[^1]) is >= 'A' and <= 'D' and var c ? c : 'A';
        var (letter, maker) = (Letter(packing), Letter(making));
        const string usine = ModuleCatalog.UsineGroup, fab = ModuleCatalog.FabricationGroup, cond = ModuleCatalog.ConditionnementGroup;
        return
        [
            (usine, "direction", "Direction"),
            (usine, "prod", "Resp. production"),
            (usine, "maint", "Maintenance"),
            (usine, "qualite", "Qualité"),
            (fab, "resp.fab", "Responsable fabrication"),
            (fab, $"fab.{char.ToLowerInvariant(maker)}", $"Chef de fabrication · Équipe {maker}"),
            (fab, $"ligne.{char.ToLowerInvariant(maker)}", $"Chef de ligne · Équipe {maker}"),
            (cond, "resp.cond", "Responsable conditionnement"),
            (cond, $"chef.{char.ToLowerInvariant(letter)}", $"Chef d'équipe · Équipe {letter}"),
            (cond, $"oper.{char.ToLowerInvariant(letter)}", $"Opérateur · Équipe {letter}"),
        ];
    }

    // The demonstration has the address of the real site (/demo beside /):
    // the browser gives both the same storage. A name of its own, so that
    // neither reads nor removes what the other keeps.
    public string StorageKey(string key) => Enabled ? "demo." + key : key;
}

// Section Spiga:Demo. DataFolder: where its databases live, outside the site
// folder. Package: the archive of database/demo_package.py, beside the site.
public sealed class DemoOptions
{
    public bool Enabled { get; set; }
    public string DataFolder { get; set; } = "";
    public string Package { get; set; } = "demo-data.zip";

    // Refuses to start on settings that could reach the plant's databases.
    // connections: the name and value of every SQL Server setting.
    public void Check(IEnumerable<KeyValuePair<string, string?>> connections)
    {
        if (!Enabled)
            return;
        var given = connections.Where(c => !string.IsNullOrWhiteSpace(c.Value)).Select(c => c.Key).ToList();
        if (given.Count > 0)
            throw new InvalidOperationException(
                $"Démonstration : {string.Join(", ", given)} est renseigné. Le site de démonstration n'ouvre jamais les bases de l'usine : retirez ce réglage.");
        if (!Path.IsPathFullyQualified(DataFolder))
            throw new InvalidOperationException("Démonstration : Spiga:Demo:DataFolder doit être le chemin complet d'un dossier.");
    }
}
