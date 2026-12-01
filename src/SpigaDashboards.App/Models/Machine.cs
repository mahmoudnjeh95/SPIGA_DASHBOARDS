namespace SpigaDashboards.App.Models;

public class Machine
{
    public string MachineId { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string MachineType { get; set; } = "";
    public string Sector { get; set; } = "";
    public string IPAddress { get; set; } = "";
    public bool IsActive { get; set; }

    // Machines.Sector holds "Pate courte" / "Pate longue" without the accent
    // (filters and slide keys compare on it); this is the text to show.
    public static string SectorLabel(string sector) => sector switch
    {
        "Pate courte" => "Pâte courte",
        "Pate longue" => "Pâte longue",
        "Pate" => "Pâte",
        _ => sector,
    };

    // Ricciarelli weighers (RIC1, RIC2): their data comes from our own
    // collector (tools/pc01-bridge/ricciarelli_collector.ps1), not StatsViewer,
    // so "no data" texts must name the collector.
    public static bool IsRicciarelli(string machineId) =>
        machineId.StartsWith("RIC", StringComparison.OrdinalIgnoreCase);

    // Who feeds the line's data, for "aucune donnée ..." texts.
    public static string DataSourceLabel(string machineId) =>
        IsRicciarelli(machineId) ? "du collecteur Ricciarelli" : "de StatsViewer";
}
