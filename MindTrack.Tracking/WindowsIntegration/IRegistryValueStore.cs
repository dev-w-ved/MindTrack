using Microsoft.Win32;

namespace MindTrack.Tracking.WindowsIntegration;

internal interface IRegistryValueStore
{
    string? GetStringValue(string subKeyPath, string? valueName = null);
    void SetStringValue(string subKeyPath, string? valueName, string value);
    void DeleteValue(string subKeyPath, string valueName);
    void DeleteSubKeyTree(string subKeyPath) => DeleteValue(subKeyPath, string.Empty);
}

internal sealed class CurrentUserRegistryStore : IRegistryValueStore
{
    public static readonly CurrentUserRegistryStore Instance = new();

    private CurrentUserRegistryStore() { }

    public string? GetStringValue(string subKeyPath, string? valueName = null)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public void SetStringValue(string subKeyPath, string? valueName, string value)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(subKeyPath);
        key?.SetValue(valueName, value, RegistryValueKind.String);
    }

    public void DeleteValue(string subKeyPath, string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public void DeleteSubKeyTree(string subKeyPath)
    {
        Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
    }
}
