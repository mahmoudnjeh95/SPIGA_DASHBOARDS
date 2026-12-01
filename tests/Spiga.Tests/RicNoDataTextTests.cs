using SpigaDashboards.App.Models;
using SpigaDashboards.App.ViewModels.Slides;

namespace Spiga.Tests;

// RIC1/RIC2 are fed by the Ricciarelli collector, not by the machine through
// StatsViewer: their "no data" texts name the collector (RIC2, 30/11/2026).
public class RicNoDataTextTests
{
    [Theory]
    [InlineData("RIC2", "Aucun relevé reçu du collecteur Ricciarelli depuis 6 h")]
    [InlineData("ric1", "Aucun relevé reçu du collecteur Ricciarelli depuis 6 h")]
    [InlineData("CC01", "Aucun relevé reçu de la machine depuis 6 h")]
    [InlineData("", "Aucun relevé reçu de la machine depuis 6 h")]
    public void Production_text_without_data_names_the_source(string machineId, string expected) =>
        Assert.Equal(expected, SlideText.Production(null, [], machineId));

    [Theory]
    [InlineData("RIC2", "Cause à définir · pas de relevé du collecteur Ricciarelli")]
    [InlineData("PL03", "Cause à définir · pas de relevé de la machine")]
    public void Stop_without_data_names_the_source(string machineId, string expected) =>
        Assert.Equal(expected, new OngoingStop { MachineId = machineId, IsNoData = true }.CauseText);

    [Fact]
    public void Stop_with_data_is_unchanged() =>
        Assert.Equal("Cause à définir", new OngoingStop { MachineId = "RIC2", IsNoData = false }.CauseText);
}
