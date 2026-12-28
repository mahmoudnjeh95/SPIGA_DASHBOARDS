namespace Spiga.UI.Services;

// The demonstration site (Spiga:Demo:Enabled): simulated data only, and the
// preview screens of the next phase. False on the live site and in the
// Windows application.
public sealed record DemoMode(bool Enabled);
