using Spiga.Core.Plant;
using Spiga.Core.Security;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// What a period, the length of a stop, MTBF and MTTR are, for the three
// screens that show them (Arrêts, Qualification, Statistiques): one
// definition, so the same button gives the same figures everywhere. The text
// under the titles (Definition, FailureDefinition) says it to the reader.
public static class StopRules
{
    public const string Definition = "Journées de production, de 06 h à 06 h · durées sans les pauses planifiées · "
                                     + "un arrêt à cheval sur deux postes compte dans chacun";

    public const string FailureDefinition = "MTBF = temps de marche des lignes ÷ nombre de pannes · MTTR = durée des pannes ÷ nombre de pannes. "
                                            + "Seules les pannes comptent (mécanique, électrique, pneumatique) ; une panne sur plusieurs postes compte une fois";

    // The last `days` production days, the one in progress included: from
    // 06:00 of the first one to now. "7 jours" of the three screens.
    public static (DateTime From, DateTime To) Range(int days, DateTime now)
        => (Shifts.ProductionDate(now).AddDays(1 - Math.Max(1, days)).AddHours(Period.DayStartHour), now);

    // Length of a saved cause without the planned breaks, as StopDetector
    // counts a detected stop.
    public static double NetMinutes(StopQualification q, IReadOnlyList<(int Start, int End)> breaks)
        => Math.Max(0, q.Minutes - BreakSchedule.OverlapMinutes(breaks, q.StopStart, q.StopEnd));

    // The failures among these causes: the pieces of one panne (one per
    // poste it covers) follow each other on the same line and count once.
    public static int FailureCount(IEnumerable<StopQualification> causes)
        => causes.Where(q => q.IsPanne).GroupBy(q => q.MachineId).Sum(line =>
        {
            var count = 0;
            DateTime? end = null;
            foreach (var q in line.OrderBy(q => q.StopStart).ThenBy(q => q.StopEnd))
            {
                if (end == null || q.StopStart > end.Value.AddMinutes(1))
                    count++;
                end = end == null || q.StopEnd > end ? q.StopEnd : end;
            }
            return count;
        });

    // The postes of a team the account may see with this right: its own
    // team(s); every team without a limit.
    public static bool Sees(Actor actor, string permission, string team) => actor.AllowsTeam(permission, team);
}
