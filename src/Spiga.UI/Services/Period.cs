using System.Globalization;
using Spiga.Core.Plant;

namespace Spiga.UI.Services;

public enum PeriodKind
{
    Today,
    Yesterday,
    Last7Days,
    Month,
    Custom,
    Last3Months,
    Last12Months,
    // The whole month before this one (payroll). Not among the usual choices
    // of PeriodPicker: a screen asks for it (Kinds).
    LastMonth,
}

// A period of the screens, in production days: a production day runs from
// 06:00 to 06:00 the next morning (the night poste belongs to the day it
// started, as the waste entries do). "Aujourd'hui" at 00:55 is therefore the
// day whose night poste is in progress: production, postes and waste of a
// period always describe the same postes.
public sealed record Period(PeriodKind Kind, DateTime CustomFrom, DateTime CustomTo)
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public const int DayStartHour = 6;

    public static Period Today(DateTime now) => new(PeriodKind.Today, Shifts.ProductionDate(now), Shifts.ProductionDate(now));

    // First and last production day, both included.
    public (DateTime First, DateTime Last) Days(DateTime now)
    {
        var today = Shifts.ProductionDate(now);
        return Kind switch
        {
            PeriodKind.Today => (today, today),
            PeriodKind.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
            PeriodKind.Last7Days => (today.AddDays(-6), today),
            PeriodKind.Month => (new DateTime(today.Year, today.Month, 1), today),
            PeriodKind.LastMonth => (new DateTime(today.Year, today.Month, 1).AddMonths(-1), new DateTime(today.Year, today.Month, 1).AddDays(-1)),
            PeriodKind.Last3Months => (today.AddMonths(-3).AddDays(1), today),
            PeriodKind.Last12Months => (today.AddYears(-1).AddDays(1), today),
            _ => (CustomFrom.Date, (CustomTo < CustomFrom ? CustomFrom : CustomTo).Date),
        };
    }

    // [From, To) in time: first day 06:00 to the morning after the last day.
    // Waste entries are dated by production day: From.Date .. To.AddDays(-1).Date.
    public (DateTime From, DateTime To) Range(DateTime now)
    {
        var (first, last) = Days(now);
        return RangeOf(first, last);
    }

    // The same for a day range chosen by dates (services, exports): the one
    // way to turn production days into times.
    public static (DateTime From, DateTime To) RangeOf(DateTime firstDay, DateTime lastDay)
        => (firstDay.Date.AddHours(DayStartHour), lastDay.Date.AddDays(1).AddHours(DayStartHour));

    // Said under a title or a total: what a "day" is on this screen.
    public const string DayRule = "journées de production, de 06 h à 06 h";

    // Another kind, starting from the days shown: « Dates » opens on them.
    public Period As(PeriodKind kind, DateTime now)
    {
        if (kind != PeriodKind.Custom || Kind == PeriodKind.Custom)
            return this with { Kind = kind };
        var (first, last) = Days(now);
        return new Period(PeriodKind.Custom, first, last);
    }

    // Dates typed by the user: never after today, the other end follows when
    // they cross.
    public Period WithFrom(DateTime day, DateTime now)
    {
        var from = Min(day.Date, Shifts.ProductionDate(now));
        return this with { CustomFrom = from, CustomTo = CustomTo < from ? from : CustomTo };
    }

    public Period WithTo(DateTime day, DateTime now)
    {
        var to = Min(day.Date, Shifts.ProductionDate(now));
        return this with { CustomTo = to, CustomFrom = CustomFrom > to ? to : CustomFrom };
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    // Calendar days (midnight to midnight), for timestamps such as the audit trail.
    // A period that includes the poste in progress reaches the present
    // moment: between midnight and 06:00 "today" is still the production
    // day before, and what happened since midnight must not be left out.
    public (DateTime From, DateTime To) CalendarRange(DateTime now)
    {
        var (first, last) = Days(now);
        var to = last.AddDays(1);
        if (IncludesNow(now) && to <= now)
            to = now.Date.AddDays(1);
        return (first, to);
    }

    public bool IncludesNow(DateTime now)
    {
        var (from, to) = Range(now);
        return now >= from && now < to;
    }

    public string Label(DateTime now)
    {
        var (from, last) = Days(now);
        return Kind switch
        {
            PeriodKind.Today when from != now.Date
                => $"Aujourd'hui : journée du {from.ToString("dddd d MMMM yyyy", French)}, poste de nuit en cours",
            PeriodKind.Today => "Aujourd'hui, " + from.ToString("dddd d MMMM yyyy", French),
            PeriodKind.Yesterday => "Hier, " + from.ToString("dddd d MMMM yyyy", French),
            PeriodKind.Month or PeriodKind.LastMonth => from.ToString("MMMM yyyy", French),
            _ when from == last => from.ToString("dddd d MMMM yyyy", French),
            _ => $"du {from.ToString(from.Year == last.Year ? "d MMM" : "d MMM yyyy", French)} au {last.ToString("d MMM yyyy", French)}",
        };
    }

    public static string KindLabel(PeriodKind kind) => kind switch
    {
        PeriodKind.Today => "Aujourd'hui",
        PeriodKind.Yesterday => "Hier",
        PeriodKind.Last7Days => "7 jours",
        PeriodKind.Month => "Mois",
        PeriodKind.LastMonth => "Mois précédent",
        PeriodKind.Last3Months => "3 mois",
        PeriodKind.Last12Months => "12 mois",
        _ => "Dates",
    };
}
