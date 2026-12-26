using System.Text;
using System.Text.Json;
using Spiga.Core.Audit;
using Spiga.Core.Staff;
using Spiga.UI.Services;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;
using Xunit;

namespace Spiga.Tests;

public sealed class AuditTextTests
{
    private static async Task<PlantData> PlantAsync(TestApp app, LiveDb live)
    {
        var settings = new AppSettings();
        var plant = new PlantData(new(live.Factory, app.AppData, settings), settings, new TeamScheduleService(settings), app.Clock);
        await plant.GetMachinesAsync();
        return plant;
    }

    // SH-09: the names of the time, not today's.
    [Fact]
    public async Task A_machine_rename_is_shown_as_it_was_typed()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var plant = await PlantAsync(app, live);
        var e = new AuditEntry { Action = AuditActions.MachineRenamed, Target = "CC01", OldValue = "Tamis CC01", NewValue = "Ligne CC01" };
        Assert.Equal(("Tamis CC01", "Ligne CC01"), AuditText.Values(e, plant));
        Assert.Equal("Contrôle CC01 (CC01)", AuditText.Object(e, plant));
        Assert.Equal("TRS cible · Contrôle CC01", AuditText.Object(new AuditEntry { Target = "TRS cible · CC01" }, plant));
    }

    // ADM-13: of the whole rules, only what changed, in French.
    [Fact]
    public void Rules_recorded_whole_show_what_changed()
    {
        var after = new AttentionRules();
        after.Machines.StopMinutes = 20;
        after.Personnel.Absence.Enabled = false;
        var changed = AuditText.Changed(JsonSerializer.Serialize(new AttentionRules()), JsonSerializer.Serialize(after))!;
        Assert.Equal(new[] { ("Machines › arrêts, après (min)", "15", "20"), ("Personnel › Absences › activée", "oui", "non") }, changed);
        Assert.Null(AuditText.Changed("Equipe A", "{pas du json"));
    }

    [Fact]
    public async Task The_export_holds_both_values()
    {
        using var app = new TestApp();
        using var live = new LiveDb();
        var csv = Encoding.UTF8.GetString(AuditText.Csv(new[]
        {
            new AuditEntry { At = new(2026, 12, 23, 8, 0, 0), UserLogin = "amel", Action = "A", Target = "CC01", OldValue = "=1+1", NewValue = "x;y" },
        }, await PlantAsync(app, live)));
        Assert.Contains("23/12/2026 08:00:00;amel;;A;Contrôle CC01 (CC01);;'=1+1;\"x;y\";", csv);
    }
}
