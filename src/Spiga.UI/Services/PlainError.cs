using System.Data.Common;
using Spiga.Core.Security;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// What a failure says on screen: a refusal of the application as it is
// written, anything else in plain French. The text of a database or of the
// system (table names, file paths) goes to the log only.
public static class PlainError
{
    public const string Log = "Le détail est dans le journal de l'application.";

    // what: « Choix non enregistré », without a final point.
    public static string Of(Exception ex, string what)
    {
        if (ex is RuleViolationException or AccessDeniedException)
            return $"{what} : {ex.Message}";
        AppLogger.Log($"{what} : {ex}");
        return IsDatabase(ex) ? $"{what} : la base de données ne répond pas. Réessayez dans un instant." : $"{what}. {Log}";
    }

    public static bool IsDatabase(Exception? ex)
        => ex is DbException or TimeoutException || ex?.InnerException is { } inner && IsDatabase(inner);
}
