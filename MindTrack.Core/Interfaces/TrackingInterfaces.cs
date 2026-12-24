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

public readonly record struct IdleEvaluation(
    bool IsIdle,
    TimeSpan TimeSinceLastInput,
    bool KeptActiveByMediaOrController,
    bool MeasurementUnavailable = false);

public interface IIdleDetector
{
    TimeSpan GetTimeSinceLastInput();
    bool TryGetTimeSinceLastInput(out TimeSpan idleDuration)
    {
        idleDuration = GetTimeSinceLastInput();
        return true;
    }
    bool IsIdle(TimeSpan threshold);
    bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) => IsIdle(threshold);

    IdleEvaluation EvaluateIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe)
    {
        if (!TryGetTimeSinceLastInput(out var inputIdle))
        {
            return new IdleEvaluation(true, TimeSpan.Zero, false, MeasurementUnavailable: true);
        }
        var isIdle = IsIdle(threshold, keepActiveDuringMedia, foregroundPid, foregroundExe);
        var keptActive = !isIdle && keepActiveDuringMedia && threshold > TimeSpan.Zero && inputIdle >= threshold;
        return new IdleEvaluation(isIdle, inputIdle, keptActive, MeasurementUnavailable: false);
    }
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
    void RepairStartupPathIfEnabled(bool startupEnabled) { }
}
