namespace Spiga.Core.Staff;

// Which justified absences lower the promotion mark of Polyvalence et
// performance (its « Présence » part: attendance rate and Bradford factor).
// Stored in the settings (SettingKeys.PromotionRule). Both on by default: the
// mark as it has always been worked out. Off: the postes missed for that
// reason are left out of the mark, as the congés are; they stay counted and
// shown on every screen.
public sealed class PromotionRule
{
    public bool CountSickLeave { get; set; } = true;
    public bool CountWorkAccident { get; set; } = true;

    // The absence is left out of the mark.
    public bool Ignores(AbsenceCode? code)
        => code == AbsenceCode.C || code == AbsenceCode.M && !CountSickLeave || code == AbsenceCode.AT && !CountWorkAccident;

    // "congés exclus", "congés, maladies et accidents du travail exclus"
    public string Excluded => (CountSickLeave, CountWorkAccident) switch
    {
        (true, true) => "congés exclus",
        (false, true) => "congés et maladies exclus",
        (true, false) => "congés et accidents du travail exclus",
        _ => "congés, maladies et accidents du travail exclus",
    };

    public string Describe()
        => $"Maladie (M) : {(CountSickLeave ? "baisse la note" : "sans effet sur la note")} ; "
           + $"accident du travail (AT) : {(CountWorkAccident ? "baisse la note" : "sans effet sur la note")}";
}
