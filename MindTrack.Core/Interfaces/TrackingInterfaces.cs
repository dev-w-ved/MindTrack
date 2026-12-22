using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface IForegroundMonitor : IDisposable
{
    event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
    ForegroundAppInfo? GetCurrentForegroundApp();
    void Start();
    void Stop();
}

public interface IIdleDetector
{
    TimeSpan GetTimeSinceLastInput();
    bool IsIdle(TimeSpan threshold);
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
