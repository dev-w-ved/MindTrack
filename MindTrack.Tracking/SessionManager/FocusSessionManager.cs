using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;

namespace MindTrack.Tracking.SessionManager;

public sealed class FocusSessionManager : IFocusManager
{
    private readonly IForegroundMonitor _foregroundMonitor;
    private readonly IWindowBlocker _windowBlocker;
    private readonly IFocusRepository _focusRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly INotificationService _notificationService;

    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _lastAlertByExe = new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> _blockedExes = new(StringComparer.OrdinalIgnoreCase);
    private FocusSessionConfig _config = new();
    private DateTimeOffset _sessionStartUtc;
    private bool _isRunning;
    private bool _isPaused;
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
        INotificationService notificationService)
    {
        _foregroundMonitor = foregroundMonitor;
        _windowBlocker = windowBlocker;
        _focusRepository = focusRepository;
        _settingsRepository = settingsRepository;
        _notificationService = notificationService;

        _foregroundMonitor.ForegroundChanged += OnForegroundChanged;
    }

    public FocusRuntimeState CurrentState
    {
        get { lock (_sync) return BuildStateLocked(); }
    }

    public event EventHandler<FocusRuntimeState>? StateChanged;
    public event EventHandler<string>? DistractionDetected;

    public async Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default)
    {
        await StopFocusAsync(completed: false, ct).ConfigureAwait(false);

        lock (_sync)
        {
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
            _isRunning = true;
            _isPaused = false;
            _isInPostFocusBreak = false;
        }

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunTimerLoopAsync(_cts.Token));

        NotifyStateChanged();

        var fg = _foregroundMonitor.GetCurrentForegroundApp();
        if (fg is not null)
            HandleForegroundApp(fg);
    }

    public void PauseFocus()
    {
        lock (_sync)
        {
            if (!_isRunning || _isPaused)
                return;
            _isPaused = true;
        }
        NotifyStateChanged();
    }

    public void ResumeFocus()
    {
        lock (_sync)
        {
            if (!_isRunning || !_isPaused)
                return;
            _isPaused = false;
        }
        NotifyStateChanged();
    }

    public async Task StopFocusAsync(bool completed = false, CancellationToken ct = default)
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
                    if (!_isRunning || _isPaused)
                        continue;

                    if (_remainingSeconds > 0)
                        _remainingSeconds--;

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
            var settings = await _settingsRepository.GetSettingsAsync(ct).ConfigureAwait(false);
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
        await StopFocusAsync(completed: false).ConfigureAwait(false);
    }
}
