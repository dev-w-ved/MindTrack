using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.SessionManager;

public sealed class FocusSessionManager : IFocusManager
{
    private readonly IForegroundMonitor _foregroundMonitor;
    private readonly IWindowBlocker _windowBlocker;
    private readonly IFocusRepository _focusRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ISettingsService _settingsService;
    private readonly bool _ownsSettingsService;
    private readonly ISystemEventMonitor? _systemEventMonitor;
    private readonly INotificationService _notificationService;

    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _lastAlertByExe = new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> _blockedExes = new(StringComparer.OrdinalIgnoreCase);
    private FocusSessionConfig _config = new();
    private DateTimeOffset _sessionStartUtc;
    private long _lastTickMono;
    private double _elapsedFraction;
    private bool _isRunning;
    private bool _isPaused;
    private bool _pausedByUser;
    private bool _pausedBySystem;
    private bool _isInPostFocusBreak;
    private int _plannedSeconds;
    private int _remainingSeconds;
    private int _breakPlannedSeconds;
    private int _blockedAttempts;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public FocusSessionManager(
        IForegroundMonitor foregroundMonitor,
        IWindowBlocker windowBlocker,
        IFocusRepository focusRepository,
        ISettingsRepository settingsRepository,
        INotificationService notificationService,
        ISystemEventMonitor? systemEventMonitor = null,
        ISettingsService? settingsService = null)
    {
        _foregroundMonitor = foregroundMonitor;
        _windowBlocker = windowBlocker;
        _focusRepository = focusRepository;
        _settingsRepository = settingsRepository;
        if (settingsService is not null)
        {
            _settingsService = settingsService;
        }
        else
        {
            _settingsService = new SettingsService(settingsRepository);
            _ownsSettingsService = true;
        }
        _systemEventMonitor = systemEventMonitor;
        _notificationService = notificationService;

        _foregroundMonitor.ForegroundChanged += OnForegroundChanged;
        if (_systemEventMonitor is not null)
        {
            _systemEventMonitor.SessionLockChanged += OnSessionLockChanged;
            _systemEventMonitor.PowerStateChanged += OnPowerStateChanged;
        }
    }

    public FocusRuntimeState CurrentState
    {
        get { lock (_sync) return BuildStateLocked(); }
    }

    public event EventHandler<FocusRuntimeState>? StateChanged;
    public event EventHandler<string>? DistractionDetected;

    public async Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopFocusInternalAsync(completed: false, ct).ConfigureAwait(false);

            lock (_sync)
            {
                if (_disposed)
                    return;

                _config = config;
                _blockedExes = config.BlockedExecutables
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e.Trim().ToLowerInvariant())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                _lastAlertByExe.Clear();

                _plannedSeconds = Math.Max(60, config.DurationMinutes * 60);
                _remainingSeconds = _plannedSeconds;
                _breakPlannedSeconds = Math.Max(0, config.BreakMinutes * 60);
                _blockedAttempts = 0;
                _sessionStartUtc = DateTimeOffset.UtcNow;
                _lastTickMono = System.Diagnostics.Stopwatch.GetTimestamp();
                _elapsedFraction = 0.0;
                _isRunning = true;
                _pausedByUser = false;
                _pausedBySystem = false;
                _isPaused = false;
                _isInPostFocusBreak = false;

                var cts = new CancellationTokenSource();
                var token = cts.Token;
                _cts = cts;
                _loopTask = Task.Run(() => RunTimerLoopAsync(token), CancellationToken.None);
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        NotifyStateChanged();

        var fg = _foregroundMonitor.GetCurrentForegroundApp();
        if (fg is not null)
            HandleForegroundApp(fg);
    }

    public void PauseFocus()
    {
        lock (_sync)
        {
            if (!_isRunning || _pausedByUser)
                return;
            _pausedByUser = true;
            _isPaused = true;
        }
        NotifyStateChanged();
    }

    public void ResumeFocus()
    {
        lock (_sync)
        {
            if (!_isRunning || (!_pausedByUser && !_isPaused))
                return;
            _pausedByUser = false;
            if (!_pausedBySystem)
            {
                _isPaused = false;
                _lastTickMono = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
        NotifyStateChanged();
    }

    public async Task StopFocusAsync(bool completed = false, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopFocusInternalAsync(completed, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopFocusInternalAsync(bool completed, CancellationToken ct)
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        FocusSessionRecord? recordToSave = null;

        lock (_sync)
        {
            if (!_isRunning)
                return;

            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;

            if (!_isInPostFocusBreak)
            {
                var elapsed = completed ? _plannedSeconds : Math.Max(0, _plannedSeconds - _remainingSeconds);
                if (completed || elapsed >= 10)
                {
                    var now = DateTimeOffset.UtcNow;
                    recordToSave = new FocusSessionRecord
                    {
                        LocalDate = _sessionStartUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        StartUtc = _sessionStartUtc,
                        EndUtc = now,
                        PlannedSeconds = _plannedSeconds,
                        CompletedSeconds = elapsed,
                        Objective = string.IsNullOrWhiteSpace(_config.Objective) ? "Deep Focus" : _config.Objective.Trim(),
                        Status = completed ? FocusSessionStatus.Completed : FocusSessionStatus.Cancelled,
                        Mode = _config.EnforcementMode,
                        BlockedAttempts = _blockedAttempts
                    };
                }
            }

            _isRunning = false;
            _pausedByUser = false;
            _pausedBySystem = false;
            _isPaused = false;
            _isInPostFocusBreak = false;
            _remainingSeconds = 0;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (loopTask is not null)
            {
                try { await loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            cts.Dispose();
        }

        if (recordToSave is not null)
        {
            await _focusRepository.SaveFocusSessionAsync(recordToSave, ct).ConfigureAwait(false);
        }

        NotifyStateChanged();
    }

    private async Task RunTimerLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var transitionToBreak = false;
                var sessionFinishedCompletely = false;
                ForegroundAppInfo? checkFg = null;

                lock (_sync)
                {
                    var nowMono = System.Diagnostics.Stopwatch.GetTimestamp();
                    var stepSec = System.Diagnostics.Stopwatch.GetElapsedTime(_lastTickMono, nowMono).TotalSeconds;
                    _lastTickMono = nowMono;

                    if (!_isRunning || _isPaused)
                        continue;

                    // Clamp step so unexpected OS sleep/resume pauses before notification never subtract away sleep hours.
                    _elapsedFraction += Math.Clamp(stepSec, 0.0, 2.5);
                    var wholeStep = (int)Math.Floor(_elapsedFraction);
                    if (wholeStep > 0)
                    {
                        _elapsedFraction -= wholeStep;
                        _remainingSeconds = Math.Max(0, _remainingSeconds - wholeStep);
                    }

                    if (_remainingSeconds <= 0)
                    {
                        if (!_isInPostFocusBreak && _breakPlannedSeconds > 0)
                        {
                            transitionToBreak = true;
                        }
                        else
                        {
                            sessionFinishedCompletely = true;
                        }
                    }
                    else if (!_isInPostFocusBreak && _blockedExes.Count > 0)
                    {
                        checkFg = _foregroundMonitor.GetCurrentForegroundApp();
                    }
                }

                if (transitionToBreak)
                {
                    await PersistCompletedFocusAndStartBreakAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (sessionFinishedCompletely)
                {
                    var wasInBreak = false;
                    lock (_sync) { wasInBreak = _isInPostFocusBreak; }
                    await CompleteSessionAsync(wasInBreak, ct).ConfigureAwait(false);
                    break;
                }

                if (checkFg is not null)
                    HandleForegroundApp(checkFg);

                NotifyStateChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when stopped early.
        }
        catch (Exception ex)
        {
            MindTrack.Core.Services.MindTrackLogger.Error("Focus", "TimerLoop", "Unexpected error inside focus timer loop.", ex);
        }
    }

    private async Task PersistCompletedFocusAndStartBreakAsync(CancellationToken ct)
    {
        FocusSessionRecord record;
        var breakMins = 0;

        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            record = new FocusSessionRecord
            {
                LocalDate = _sessionStartUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                StartUtc = _sessionStartUtc,
                EndUtc = now,
                PlannedSeconds = _plannedSeconds,
                CompletedSeconds = _plannedSeconds,
                Objective = string.IsNullOrWhiteSpace(_config.Objective) ? "Deep Focus" : _config.Objective.Trim(),
                Status = FocusSessionStatus.Completed,
                Mode = _config.EnforcementMode,
                BlockedAttempts = _blockedAttempts
            };

            _isInPostFocusBreak = true;
            _plannedSeconds = _breakPlannedSeconds;
            _remainingSeconds = _breakPlannedSeconds;
            breakMins = _breakPlannedSeconds / 60;
        }

        await _focusRepository.SaveFocusSessionAsync(record, ct).ConfigureAwait(false);
        await SendFocusNotificationAsync("Focus Session Complete", $"Great work! Starting your {breakMins}-minute break.", ct).ConfigureAwait(false);
        NotifyStateChanged();
    }

    private async Task CompleteSessionAsync(bool wasBreakFinishing, CancellationToken ct)
    {
        FocusSessionRecord? record = null;
        var focusMins = 0;

        lock (_sync)
        {
            if (!_isRunning)
                return;

            if (!wasBreakFinishing)
            {
                record = new FocusSessionRecord
                {
                    LocalDate = _sessionStartUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    StartUtc = _sessionStartUtc,
                    EndUtc = DateTimeOffset.UtcNow,
                    PlannedSeconds = _plannedSeconds,
                    CompletedSeconds = _plannedSeconds,
                    Objective = string.IsNullOrWhiteSpace(_config.Objective) ? "Deep Focus" : _config.Objective.Trim(),
                    Status = FocusSessionStatus.Completed,
                    Mode = _config.EnforcementMode,
                    BlockedAttempts = _blockedAttempts
                };
                focusMins = _plannedSeconds / 60;
            }

            _isRunning = false;
            _isPaused = false;
            _isInPostFocusBreak = false;
            _remainingSeconds = 0;
        }

        if (record is not null)
        {
            await _focusRepository.SaveFocusSessionAsync(record, ct).ConfigureAwait(false);
            await SendFocusNotificationAsync("Focus Session Complete", $"Completed {focusMins}m focus session.", ct).ConfigureAwait(false);
        }
        else
        {
            await SendFocusNotificationAsync("Break Complete", "Focus break finished. Ready when you are!", ct).ConfigureAwait(false);
        }

        NotifyStateChanged();
    }

    private void OnForegroundChanged(object? sender, ForegroundAppInfo? app)
    {
        if (_disposed || app is null)
            return;

        HandleForegroundApp(app);
    }

    private void HandleForegroundApp(ForegroundAppInfo app)
    {
        FocusEnforcementMode mode;
        var shouldAct = false;
        var shouldNotify = false;

        lock (_sync)
        {
            if (!_isRunning || _isPaused || _isInPostFocusBreak)
                return;

            if (!_blockedExes.Contains(app.ExecutableName))
                return;

            mode = _config.EnforcementMode;
            var now = DateTimeOffset.UtcNow;
            var cooldown = mode == FocusEnforcementMode.Strict ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);

            if (!_lastAlertByExe.TryGetValue(app.ExecutableName, out var last) || now - last >= cooldown)
            {
                _lastAlertByExe[app.ExecutableName] = now;
                shouldNotify = true;
            }

            shouldAct = true;
        }

        if (!shouldAct)
            return;

        if (mode == FocusEnforcementMode.Strict)
        {
            if (_windowBlocker.TryMinimizeForegroundWindow(app.ProcessId, app.ExecutableName))
            {
                lock (_sync) { _blockedAttempts++; }
                var msg = $"Focus Shield minimized {app.DisplayName} during Strict Focus.";
                DistractionDetected?.Invoke(this, msg);
                if (shouldNotify)
                    _notificationService.ShowNotification("Focus Shield Active", msg, isWarning: true);
                NotifyStateChanged();
            }
        }
        else if (shouldNotify)
        {
            var msg = $"Soft-block reminder: {app.DisplayName} is on your focus list.";
            DistractionDetected?.Invoke(this, msg);
            _notificationService.ShowNotification("Focus Reminder (Soft-Block)", msg, isWarning: true);
        }
    }

    private async Task SendFocusNotificationAsync(string title, string message, CancellationToken ct)
    {
        try
        {
            var settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
            if (settings.ShowFocusNotifications)
            {
                _notificationService.ShowNotification(title, message);
            }
        }
        catch (Exception ex)
        {
            MindTrack.Core.Services.MindTrackLogger.Warning("Focus", "Notifications", "Failed checking focus notification setting.", ex);
        }
    }

    private void OnSessionLockChanged(object? sender, bool isLocked) => HandleSystemPause(isLocked);

    private void OnPowerStateChanged(object? sender, bool isSuspended) => HandleSystemPause(isSuspended);

    private void HandleSystemPause(bool shouldPause)
    {
        var changed = false;
        lock (_sync)
        {
            if (!_isRunning)
                return;

            if (shouldPause)
            {
                if (!_pausedBySystem)
                {
                    _pausedBySystem = true;
                    _isPaused = true;
                    changed = true;
                }
            }
            else if (_pausedBySystem)
            {
                _pausedBySystem = false;
                _isPaused = _pausedByUser;
                if (!_isPaused)
                    _lastTickMono = System.Diagnostics.Stopwatch.GetTimestamp();
                changed = true;
            }
        }

        if (changed)
            NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        StateChanged?.Invoke(this, CurrentState);
    }

    private FocusRuntimeState BuildStateLocked()
    {
        var progress = _plannedSeconds > 0 && _isRunning
            ? Math.Clamp(1.0 - ((double)_remainingSeconds / _plannedSeconds), 0.0, 1.0)
            : 0.0;

        return new FocusRuntimeState(
            _isRunning,
            _isPaused,
            _isInPostFocusBreak,
            _remainingSeconds,
            _plannedSeconds,
            progress,
            _config.Objective,
            _config.EnforcementMode,
            _blockedAttempts,
            _config.BlockedExecutables,
            _config.BlockedWebsites);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _foregroundMonitor.ForegroundChanged -= OnForegroundChanged;
        if (_systemEventMonitor is not null)
        {
            _systemEventMonitor.SessionLockChanged -= OnSessionLockChanged;
            _systemEventMonitor.PowerStateChanged -= OnPowerStateChanged;
        }
        await StopFocusAsync(completed: false).ConfigureAwait(false);
        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
            disposableSettings.Dispose();
        _lifecycleLock.Dispose();
    }
}
