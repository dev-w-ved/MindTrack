using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface IForegroundMonitor : IDisposable
{
    event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
    event EventHandler<string>? HookFaulted { add { } remove { } }
    bool IsHookActive => true;
    string? LastError => null;
    bool TryStart(out string? error)
    {
        Start();
        error = null;
        return true;
    }
    ForegroundAppInfo? GetCurrentForegroundApp();
    void Start();
    void Stop();
}

public interface IIdleDetector
{
    TimeSpan GetTimeSinceLastInput();
    bool IsIdle(TimeSpan threshold);
    bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) => IsIdle(threshold);
}

public interface ISystemEventMonitor : IDisposable
{
    event EventHandler<bool>? SessionLockChanged;
    event EventHandler<bool>? PowerStateChanged;
    void Start();
    void Stop();
}

public interface IStartupManager
{
    bool IsStartupEnabled();
    void SetStartupEnabled(bool enabled);
}
