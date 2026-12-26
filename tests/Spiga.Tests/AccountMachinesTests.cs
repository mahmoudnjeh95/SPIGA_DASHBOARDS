using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using SpigaDashboards.App.ViewModels.Slides;
using Xunit;

namespace Spiga.Tests;

// « Mes machines »: each account (a TV account, typically) chooses the
// machines it shows, itself or through an administrator (Accès > Écran du
// compte); its deck, lines and plant figures are worked out over them alone,
// and one account's choice never changes another's.
public sealed class AccountMachinesTests
{
    private static readonly List<Machine> Plant = new[]
    {
        ("CC01", "Couscous"), ("CC02", "Couscous"), ("CC03", "Couscous"), ("CC04", "Couscous"),
        ("PC01", "Pate courte"), ("PC02", "Pate courte"), ("PC03", "Pate courte"),
        ("PL01", "Pate longue"), ("PL02", "Pate longue"), ("PL03", "Pate longue"), ("RIC1", "Pate"), ("RIC2", "Pate"),
    }.Select(m => new Machine { MachineId = m.Item1, MachineName = m.Item1, Sector = m.Item2, IsActive = true }).ToList();

    private static readonly List<DashboardLine> Lines = DashboardLine.Defaults();

    private static List<Machine> Only(params string[] ids) => Plant.Where(m => ids.Contains(m.MachineId)).ToList();

    [Fact]
    public void The_choice_keeps_its_machines_and_falls_back_to_all_when_none_is_left()
    {
        Assert.Equal(Plant, new SlideChoice().MachinesOf(Plant));
        Assert.False(new SlideChoice().Narrows(Plant));

        var mine = new SlideChoice { Machines = { "cc03", "CC04" } };
        Assert.Equal(new[] { "CC03", "CC04" }, mine.MachinesOf(Plant).Select(m => m.MachineId));
        Assert.True(mine.Narrows(Plant));
        // Its machines gone from the account's scope: every machine, never an empty screen.
        Assert.Equal(Only("PC01", "PC02"), mine.MachinesOf(Only("PC01", "PC02")));

        // Every machine ticked = all (those added later too); none = refused.
        Assert.Empty(SlideChoice.MachinesKept(Plant, Plant.Select(m => m.MachineId)));
        Assert.Equal(new[] { "CC03" }, SlideChoice.MachinesKept(Plant, new[] { "CC03", "ZZ99" }));
        Assert.Throws<RuleViolationException>(() => SlideChoice.MachinesKept(Plant, Array.Empty<string>()));
    }

    [Fact]
    public void Saving_the_slides_keeps_the_machines_and_the_ticker_unless_given()
    {
        var deck = WebDeck.Default(Only("CC03", "CC04"), Only("CC03", "CC04"), Lines, selection: true);
        var rows = deck.Select(s => new SlideSetting { Key = s.Key, Enabled = true }).ToList();
        var first = new SlidePickResult(deck, rows, new List<string> { "CC03", "CC04" }, false).ChoiceAfter(new SlideChoice());
        Assert.Equal(new[] { "CC03", "CC04" }, first.Machines);
        Assert.False(first.ShowTicker);
        var again = SlideChoice.Of(deck, rows, first);
        Assert.True(again.Same(first));
        Assert.False(again.Same(new SlideChoice { Machines = { "CC03" }, ShowTicker = false }));
    }

    [Fact]
    public void The_deck_of_a_selection_has_only_its_lines_and_says_selection()
    {
        // CC1 and two machines of PL1+PL2: no PC1 « en préparation », no other line.
        var mine = Only("CC03", "CC04", "RIC2", "PL03");
        var keys = WebDeck.Default(mine, mine, Lines, selection: true).Select(s => s.Key).ToList();
        Assert.Equal(new[]
        {
            "etat", "ligne:CC1", "machine:CC03", "machine:CC04", "ligne:PL1+PL2", "machine:RIC2", "machine:PL03",
            "synthese-ligne:CC1", "synthese-ligne:PL1+PL2", "usine", "usine-mois",
        }, keys);
        // The plant slides over the two lines chosen.
        var plant = WebDeck.Default(mine, mine, Lines, selection: true).OfType<PlantSlideDescriptor>().Single();
        Assert.Equal(new[] { "CC1", "PL1+PL2" }, plant.Lines);

        // Every machine: PC1 keeps its planned machine, as before.
        Assert.Contains("ligne:PC1", WebDeck.Default(Plant, Plant, Lines).Select(s => s.Key));
        var pc1Only = Only("CC03");
        Assert.DoesNotContain("ligne:PC1", WebDeck.Default(pc1Only, pc1Only, Lines, selection: true).Select(s => s.Key));

        string Name(string id) => id;
        Assert.Equal("Vue usine - toutes les lignes", WebDeck.Label(plant, Name, Lines));
        Assert.Equal("Vue sélection - machines choisies", WebDeck.Label(plant, Name, Lines, selection: true));
        Assert.Equal("Cumul sélection - mois en cours", WebDeck.Label(new PlantMonthSlideDescriptor(plant.Lines), Name, Lines, selection: true));
    }

    [Fact]
    public async Task Each_account_keeps_its_own_machines_within_its_scope_and_an_administrator_can_set_them()
    {
        using var app = new TestApp();
        using var live = new LiveDb(); // machines PC01 and CC01
        var admin = await app.SetupAdminAsync();
        var settings = new AppSettings();
        var deck = new DashboardDeckService(live.Factory, app.Options, settings, new TeamScheduleService(settings), app.Clock, app.Settings);
        var screens = new AccountScreenService(deck, app.Admin, app.Auth, new ScreenDocumentService(app.Settings, app.Clock));

        var tv1 = await app.UserAsync(admin, "tv.cc", "ecran-tv");
        var tv2 = await app.UserAsync(admin, "tv.pc", "ecran-tv");
        var otherAdmin = await app.UserAsync(admin, "admin.deux", "admin");

        // Two administrators, each their own machines.
        await deck.SaveSlideChoiceAsync(admin, "PC-A", "tv", new SlideChoice { Machines = { "PC01" } });
        await deck.SaveSlideChoiceAsync(otherAdmin, "PC-B", "tv", new SlideChoice { Machines = { "CC01" }, ShowTicker = false });
        Assert.Equal(new[] { "PC01" }, (await deck.SlideChoiceAsync(admin, "PC-B", "kiosk")).Machines);
        var second = await deck.SlideChoiceAsync(otherAdmin, "PC-A", "tv");
        Assert.Equal(new[] { "CC01" }, second.Machines);
        Assert.False(second.ShowTicker);

        // An administrator sets a TV account's screen: the account reads it, the other TV does not.
        var screen = await screens.LoadAsync(admin, tv1.User);
        Assert.NotNull(screen);
        Assert.Equal(new[] { "CC01", "PC01" }, screen!.Machines.Select(m => m.MachineId).Order());
        await screens.SaveAsync(admin, tv1.User, new SlideChoice { Machines = { "CC01" } });
        Assert.Equal(new[] { "CC01" }, (await deck.SlideChoiceAsync(tv1, "PC-TV", "tv")).Machines);
        Assert.Empty((await deck.SlideChoiceAsync(tv2, "PC-TV", "tv")).Machines);
        // Nor the administrator's own.
        Assert.Equal(new[] { "PC01" }, (await deck.SlideChoiceAsync(admin, "PC-A", "tv")).Machines);

        // Never past the account's scope; an unknown machine is refused too.
        var chef = await app.UserAsync(admin, "tv.couscous",
            TestApp.As(await app.RoleAsync("ecran-tv"), new DataScope(new[] { Sectors.Couscous }, TestApp.DefaultTeam, Array.Empty<string>())));
        await Assert.ThrowsAsync<AccessDeniedException>(() => deck.SaveSlideChoiceAsync(chef, "PC-TV", "tv", new SlideChoice { Machines = { "PC01" } }));
        await Assert.ThrowsAsync<AccessDeniedException>(() => screens.SaveAsync(admin, chef.User, new SlideChoice { Machines = { "PC01" } }));
        await Assert.ThrowsAsync<AccessDeniedException>(() => deck.SaveSlideChoiceAsync(admin, "PC-A", "tv", new SlideChoice { Machines = { "ZZ99" } }));

        // Only someone who manages the account sets its screen.
        await Assert.ThrowsAsync<AccessDeniedException>(() => screens.SaveAsync(tv2, tv1.User, new SlideChoice()));
    }
}
