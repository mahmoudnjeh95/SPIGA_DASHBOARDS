using System.Runtime.CompilerServices;

namespace Spiga.Tests;

// The settings file of the tests is a temporary one: a test that saves the
// settings must never write over those of the application installed on the
// same PC (the server runs both).
internal static class TestSettingsFolder
{
    [ModuleInitializer]
    internal static void Use()
        => Environment.SetEnvironmentVariable("SPIGA_SETTINGS_DIR", Path.Combine(Path.GetTempPath(), "spiga-tests-settings"));
}
