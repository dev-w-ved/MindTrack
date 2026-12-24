using MindTrack.Core.Interfaces;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.WindowsIntegration;

public sealed class RegistryStartupManager : IStartupManager
{
    private const string DefaultRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MindTrack";
    private readonly string _runKeyPath;
    private readonly string? _exePathOverride;
    private readonly IRegistryValueStore _registry;

    public RegistryStartupManager() : this(DefaultRunKeyPath, null, CurrentUserRegistryStore.Instance) { }

    internal RegistryStartupManager(string runKeyPathOverride, string? exePathOverride = null, IRegistryValueStore? registry = null)
    {
        _runKeyPath = string.IsNullOrWhiteSpace(runKeyPathOverride) ? DefaultRunKeyPath : runKeyPathOverride;
        _exePathOverride = exePathOverride;
        _registry = registry ?? CurrentUserRegistryStore.Instance;
    }

    public bool IsStartupEnabled()
    {
        try
        {
            var val = _registry.GetStringValue(_runKeyPath, ValueName);
            return !string.IsNullOrWhiteSpace(val);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Startup", "RegistryRead", "Could not read Windows startup registry entry.", ex);
            return false;
        }
    }

    public void SetStartupEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var exePath = ResolveExecutablePath();
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    _registry.SetStringValue(_runKeyPath, ValueName, $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                _registry.DeleteValue(_runKeyPath, ValueName);
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Startup", "RegistryWrite", $"Could not update Windows startup setting (enabled={enabled}).", ex);
        }
    }

    public void RepairStartupPathIfEnabled(bool startupEnabled)
    {
        if (!startupEnabled)
            return;

        var exePath = ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        var expectedValue = $"\"{exePath}\" --minimized";
        try
        {
            var existingValue = _registry.GetStringValue(_runKeyPath, ValueName);
            if (string.Equals(existingValue?.Trim(), expectedValue, StringComparison.OrdinalIgnoreCase))
                return;

            SetStartupEnabled(true);
            MindTrackLogger.Info("Startup", "RegistryRepair", "Repaired Windows startup registry entry path to match current executable.");
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Startup", "RegistryRepair", "Could not verify or repair Windows startup registry entry.", ex);
        }
    }

    private string? ResolveExecutablePath() =>
        !string.IsNullOrWhiteSpace(_exePathOverride) ? _exePathOverride : Environment.ProcessPath;
}
