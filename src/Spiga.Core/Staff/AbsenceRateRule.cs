namespace Spiga.Core.Staff;

// Whether the congés (C) count in « Taux d'absence » of Absences et retards.
// Stored in the settings (SettingKeys.AbsenceRateRule). On by default: the
// rate as it has always been worked out. Off: the postes on leave are left
// out altogether, nobody was expected on them; they stay in the lists, the
// calendar and the payroll export.
public sealed class AbsenceRateRule
{
    public bool CountLeave { get; set; } = true;

    // Pointed: people-postes present or absent, those left out excepted.
    public AbsenceRate Of(IEnumerable<AttendanceLine> lines)
    {
        int absent = 0, pointed = 0, leftOut = 0;
        foreach (var l in lines)
        {
            if (l.Status is not (LineStatus.Present or LineStatus.Absent))
                continue;
            if (!CountLeave && l is { Status: LineStatus.Absent, Absence: AbsenceCode.C })
            {
                leftOut++;
                continue;
            }
            pointed++;
            if (l.Status == LineStatus.Absent)
                absent++;
        }
        return new AbsenceRate(absent, pointed, leftOut);
    }

    public string Describe() => $"Congés (C) : {(CountLeave ? "comptés" : "non comptés")} dans le taux d'absence";
}

public readonly record struct AbsenceRate(int Absent, int Pointed, int LeaveLeftOut)
{
    // Null when nobody was pointed.
    public double? Percent => Pointed == 0 ? null : 100.0 * Absent / Pointed;
}
