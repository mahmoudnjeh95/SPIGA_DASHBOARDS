using System.Globalization;

namespace Spiga.Core;

// Number agreement of the screens' French: 0 and 1 take the singular,
// 2 and more the plural ("0 machine", "1 machine", "2 machines"), instead
// of "machine(s)".
public static class Plural
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    // The word alone, agreed with n. Plural = singular + "s" unless given.
    public static string Word(double n, string singular, string? plural = null)
        => Math.Abs(n) >= 2 ? plural ?? singular + "s" : singular;

    // "1 machine", "12 machines", "1 240 sacs".
    public static string Of(long n, string singular, string? plural = null)
        => n.ToString("N0", French) + " " + Word(n, singular, plural);
}
