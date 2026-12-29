namespace MindTrack.Core.Services;

/// <summary>
/// Centralized user-facing TYME brand identity metadata.
/// Internal technical identifiers (database path, named pipe, native host ID, mutex)
/// intentionally retain legacy MindTrack names for seamless upgrade compatibility.
/// </summary>
public static class BrandInfo
{
    public const string ProductName = "TYME";
    public const string Subtitle = "DIGITAL WELLBEING";
    public const string FullName = "TYME Digital Wellbeing";
    public const string Tagline = "Understand your time. Take control of your day.";
    public const string ShortDescription = "Your digital wellbeing companion for Windows.";
    public const string Description = "TYME is a Windows digital wellbeing application that helps you understand and manage your screen time.";
    public const string LegacyProductName = "MindTrack";
    public const string Publisher = "TYME Contributors";
}
