using Spiga.Core.Security;
using Spiga.UI.Demo;
using SpigaDashboards.App.Models;

namespace Spiga.Tests;

// The simulated production lines of the demonstration site.
public class FabricationDemoTests
{
    private sealed class At(DateTime local) : TimeProvider
    {
        public DateTime Local = local;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(DateTime.SpecifyKind(Local, DateTimeKind.Local)).ToUniversalTime();
    }

    private static List<(string, int, double, double, double, string)> Figures(FabricationDemo demo)
        => demo.Postes(demo.Today, demo.Today).Select(p => (p.Line.Id, p.ShiftId, p.Tonnes, p.WasteKg, p.StopMinutes, p.OrderNo)).ToList();

    private static readonly DateTime Now = new(2026, 12, 29, 10, 17, 0);

    [Fact]
    public void Same_figures_for_everyone_and_they_only_grow()
    {
        var clock = new At(Now);
        FabricationDemo a = new(clock, new AppSettings()), b = new(clock, new AppSettings());
        Assert.Equal(Figures(a), Figures(b));
        var before = a.Postes(a.Today, a.Today).Sum(p => p.Tonnes);
        clock.Local = Now.AddHours(1);
        Assert.True(a.Postes(a.Today, a.Today).Sum(p => p.Tonnes) > before);
    }

    [Fact]
    public void Figures_are_plausible_over_two_weeks_and_never_in_the_future()
    {
        var clock = new At(Now);
        var demo = new FabricationDemo(clock, new AppSettings());
        for (var h = 0; h < 14 * 24; h += 5)
        {
            clock.Local = Now.AddHours(h);
            foreach (var line in demo.Lines)
            {
                var live = demo.Live(line.Id);
                Assert.True(live.Since <= demo.Now && live.Poste.Tonnes >= 0);
            }
            Assert.All(demo.Stops(demo.Today.AddDays(-1), demo.Today), s => Assert.True(s.Start < demo.Now && (s.End ?? demo.Now) <= demo.Now));
        }
        foreach (var line in demo.Lines)
        {
            var kpi = FabKpi.Of(demo.Postes(demo.Today.AddDays(-14), demo.Today.AddDays(-1), line.Id));
            Assert.InRange(kpi.Trs!.Value, 70, 95);
            Assert.InRange(kpi.Humidity!.Value, 11, 13);
            Assert.Equal(kpi.Trs.Value, kpi.Dispo!.Value * kpi.Perf!.Value * kpi.Qualite!.Value / 10000, 1);
        }
        Assert.NotEmpty(demo.Orders());
        Assert.Equal(3, demo.Forecasts().Count);
    }

    [Fact]
    public void The_preview_screens_are_kept_for_the_demonstration_site()
        => Assert.Equal(6, ModuleCatalog.Navigation.Count(n => n.DemoOnly));
}
