using System.Globalization;

namespace Spiga.UI.Services;

// One cell of the CSV exports (separator ';', opened in Excel by payroll and HR).
//  - Formula injection: a text starting with = + - @ (or a tab / carriage
//    return before one) would be run by Excel as a formula, e.g. an employee
//    named =HYPERLINK(...). Such a cell is written with a leading apostrophe,
//    which Excel shows as plain text. A plain number (-2, -1,5) is left as is.
//  - A cell holding ';', '"', a carriage return or a newline is quoted, its
//    quotes doubled, so the rows and columns stay in place.
public static class CsvCell
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public static string Escape(string? value)
    {
        var text = value ?? "";
        if (IsFormula(text))
            text = "'" + text;
        return text.IndexOfAny(new[] { ';', '"', '\r', '\n' }) >= 0
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }

    public static string Row(IEnumerable<string?> cells) => string.Join(";", cells.Select(Escape));

    private static bool IsFormula(string text)
    {
        if (text.Length == 0)
            return false;
        if (text[0] is '\t' or '\r')
            return true;
        if (text[0] is not ('=' or '+' or '-' or '@'))
            return false;
        // Strictly a number: a sign, digits and one decimal mark (the exports
        // write no thousands separator); "+33 6 00" or "-1-1" are not.
        const NumberStyles plain = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return !double.TryParse(text, plain, Fr, out _) && !double.TryParse(text, plain, CultureInfo.InvariantCulture, out _);
    }
}
