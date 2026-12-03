using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Services;

// Which of the 4 rotating teams is on a given poste, as a pure function of
// (shift date, ShiftId) against the configurable roster in AppSettings.TeamRotation.
// Deliberately stateless and DB-free: team attribution for a past ProductionBucket
// (Stage 6 history) uses the exact same lookup as the live "who's on now"
// display, just fed that lot's own StartTime/ShiftId instead of DateTime.Now.
public class TeamScheduleService
{
    private readonly AppSettings _settings;

    public TeamScheduleService(AppSettings settings)
    {
        _settings = settings;
    }

    // Configured team names in alphabetical order (Equipe A, B, C, D) so every
    // table, chart and filter compares the teams side by side the same way,
    // whatever order they were typed in the roster (blank entries skipped).
    // Display order only: the rotation looks teams up by index in
    // _settings.TeamRotation.TeamNames, never through this list.
    public IReadOnlyList<string> TeamNames
        => _settings.TeamRotation.TeamNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct()
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    // Nuit (22h-06h) spans midnight: a lot or "now" between 00:00 and 06:00
    // belongs to the Nuit poste that started the previous calendar day.
    public static DateTime GetShiftDate(DateTime timestamp, int shiftId)
        => shiftId == 3 && timestamp.Hour < 6 ? timestamp.Date.AddDays(-1) : timestamp.Date;

    public string GetCurrentTeam(DateTime now)
    {
        var shiftId = KpiCalculator.CurrentShiftId(now);
        return GetTeamForShift(GetShiftDate(now, shiftId), shiftId);
    }

    // Team that worked a bucket's hour; "Sans equipe" for a poste with no team
    // assigned, or a day bucket (no poste).
    public string TeamOf(ProductionBucket lot)
    {
        var team = GetTeamForShift(GetShiftDate(lot.StartTime, lot.ShiftId), lot.ShiftId);
        return string.IsNullOrEmpty(team) ? NoTeam : team;
    }

    public const string NoTeam = "Sans équipe";

    public string GetTeamForShift(DateTime shiftDate, int shiftId)
    {
        var rotation = _settings.TeamRotation;
        var cycleLength = rotation.Pattern.Count == 0 ? 0 : rotation.Pattern.Max(p => p.CycleDay) + 1;
        if (cycleLength <= 0)
            return "";

        var daysSinceStart = (int)(shiftDate.Date - rotation.RotationStartDate.Date).TotalDays;
        var cycleDay = ((daysSinceStart % cycleLength) + cycleLength) % cycleLength;

        var entry = rotation.Pattern.FirstOrDefault(p => p.CycleDay == cycleDay && p.ShiftId == shiftId);
        if (entry is null || entry.TeamIndex < 0 || entry.TeamIndex >= rotation.TeamNames.Length)
            return "";

        return rotation.TeamNames[entry.TeamIndex];
    }
}
