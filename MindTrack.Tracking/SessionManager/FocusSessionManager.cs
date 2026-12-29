using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.SessionManager;

public sealed class FocusSessionManager : IFocusManager
{
    private const int CheckpointIntervalSeconds = 15;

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
    private bool _pausedByLock;
    private bool _pausedBySuspend;
    private bool _isInPostFocusBreak;
    private int _plannedSeconds;
    private int _remainingSeconds;
    private int _breakPlannedSeconds;
    private int _blockedAttempts;
    private long _activeFocusSessionId;
    private int _lastCheckpointCompletedSeconds;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _disposeSignaled;
    private volatile bool _disposed;
    private volatile bool _showFocusNotifications = true;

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

        _settingsService.SettingsChanged += OnSettingsChanged;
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

            try
            {
                var currentSettings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
                _showFocusNotifications = currentSettings.ShowFocusNotifications;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* Keep last known notification preference. */ }

            FocusSessionRecord? initialRecord = null;
            lock (_sync)
            {
                if (_disposed)
                    return;

                _config = config;
                var normalizedBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in config.BlockedExecutables)
                {
                    if (string.IsNullOrWhiteSpace(entry))
                        continue;

                    var norm = AppIdentityHelper.NormalizeExecutableName(entry);
                    if (norm == AppIdentityHelper.UnknownExecutableName)
                        continue;

                    normalizedBlocked.Add(norm);
                    if (!norm.Contains('.', StringComparison.Ordinal))
                        normalizedBlocked.Add(norm + ".exe");
                }
                _blockedExes = normalizedBlocked;
                _lastAlertByExe.Clear();

                _plannedSeconds = Math.Max(60, config.DurationMinutes * 60);
                _remainingSeconds = _plannedSeconds;
                _breakPlannedSeconds = Math.Max(0, config.BreakMinutes * 60);
                _blockedAttempts = 0;
                _activeFocusSessionId = 0;
                _lastCheckpointCompletedSeconds = 0;
                _sessionStartUtc = DateTimeOffset.UtcNow;
                _lastTickMono = System.Diagnostics.Stopwatch.GetTimestamp();
                _elapsedFraction = 0.0;
                _isRunning = true;
                _pausedByUser = false;
                _pausedByLock = false;
                _pausedBySuspend = false;
                _isPaused = false;
                _isInPostFocusBreak = false;

                initialRecord = BuildSessionRecordLocked(FocusSessionStatus.Active, completedSeconds: 0, _sessionStartUtc);
            }

            if (initialRecord is not null)
            {
                try
                {
                    var insertedId = await _focusRepository.SaveFocusSessionAsync(initialRecord, ct).ConfigureAwait(false);
                    lock (_sync)
                    {
                        _activeFocusSessionId = insertedId;
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_sync)
                    {
                        _isRunning = false;
                        _remainingSeconds = 0;
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    MindTrackLogger.Warning("Focus", "PersistStart", "Could not insert initial focus session checkpoint.", ex);
                }
            }

            lock (_sync)
            {
                if (_disposed || !_isRunning)
                    return;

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
            if (!_pausedByLock && !_pausedBySuspend)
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
        long sessionIdToDelete = 0;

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
                    recordToSave = BuildSessionRecordLocked(
                        completed ? FocusSessionStatus.Completed : FocusSessionStatus.Cancelled,
                        elapsed,
                        DateTimeOffset.UtcNow);
                }
                else
                {
                    sessionIdToDelete = _activeFocusSessionId;
                }
            }

            _activeFocusSessionId = 0;
            _lastCheckpointCompletedSeconds = 0;
            _isRunning = false;
            _pausedByUser = false;
            _pausedByLock = false;
            _pausedBySuspend = false;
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
            await SaveOrUpdateFocusRecordAsync(recordToSave, ct).ConfigureAwait(false);
        }
        else if (sessionIdToDelete > 0)
        {
            await _focusRepository.DeleteFocusSessionAsync(sessionIdToDelete, ct).ConfigureAwait(false);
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
                FocusSessionRecord? checkpointRecord = null;
                var shouldCheckForeground = false;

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
                    else
                    {
                        if (!_isInPostFocusBreak && _activeFocusSessionId > 0)
                        {
                            var elapsed = Math.Max(0, _plannedSeconds - _remainingSeconds);
                            if (elapsed - _lastCheckpointCompletedSeconds >= CheckpointIntervalSeconds)
                            {
                                _lastCheckpointCompletedSeconds = elapsed;
                                checkpointRecord = BuildSessionRecordLocked(FocusSessionStatus.Active, elapsed, DateTimeOffset.UtcNow);
                            }
                        }

                        if (!_isInPostFocusBreak && _blockedExes.Count > 0)
                        {
                            shouldCheckForeground = true;
                        }
                    }
                }

                ForegroundAppInfo? checkFg = shouldCheckForeground ? _foregroundMonitor.GetCurrentForegroundApp() : null;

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

                if (checkpointRecord is not null)
                {
                    try
                    {
                        await SaveOrUpdateFocusRecordAsync(checkpointRecord, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        MindTrackLogger.Warning("Focus", "PersistCheckpoint", "Periodic focus checkpoint save failed.", ex);
                    }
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

    public Task FlushCheckpointAsync(CancellationToken ct = default) =>
        FlushCheckpointAsync(overrideCompletedSeconds: null, ct);

    internal async Task FlushCheckpointAsync(int? overrideCompletedSeconds = null, CancellationToken ct = default)
    {
        FocusSessionRecord? checkpoint = null;
        lock (_sync)
        {
            if (!_isRunning || _isInPostFocusBreak || _activeFocusSessionId <= 0)
                return;

            var elapsed = overrideCompletedSeconds ?? Math.Max(0, _plannedSeconds - _remainingSeconds);
            _lastCheckpointCompletedSeconds = elapsed;
            checkpoint = BuildSessionRecordLocked(FocusSessionStatus.Active, elapsed, DateTimeOffset.UtcNow);
        }

        if (checkpoint is not null)
        {
            await SaveOrUpdateFocusRecordAsync(checkpoint, ct).ConfigureAwait(false);
        }
    }

    private FocusSessionRecord BuildSessionRecordLocked(FocusSessionStatus status, int completedSeconds, DateTimeOffset endUtc) => new()
    {
        Id = _activeFocusSessionId,
        LocalDate = _sessionStartUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        StartUtc = _sessionStartUtc,
        EndUtc = endUtc,
        PlannedSeconds = _plannedSeconds,
        CompletedSeconds = Math.Max(0, completedSeconds),
        Objective = string.IsNullOrWhiteSpace(_config.Objective) ? "Deep Focus" : _config.Objective.Trim(),
        Status = status,
        Mode = _config.EnforcementMode,
        BlockedAttempts = _blockedAttempts
    };

    private async Task SaveOrUpdateFocusRecordAsync(FocusSessionRecord record, CancellationToken ct)
    {
        if (record.Id > 0)
        {
            await _focusRepository.UpdateFocusSessionAsync(record, ct).ConfigureAwait(false);
        }
        else
        {
            await _focusRepository.SaveFocusSessionAsync(record, ct).ConfigureAwait(false);
        }
    }

    private async Task PersistCompletedFocusAndStartBreakAsync(CancellationToken ct)
    {
        FocusSessionRecord record;
        var breakMins = 0;

        lock (_sync)
        {
            record = BuildSessionRecordLocked(FocusSessionStatus.Completed, _plannedSeconds, DateTimeOffset.UtcNow);
            _activeFocusSessionId = 0;
            _lastCheckpointCompletedSeconds = 0;

            _isInPostFocusBreak = true;
            _plannedSeconds = _breakPlannedSeconds;
            _remainingSeconds = _breakPlannedSeconds;
            breakMins = _breakPlannedSeconds / 60;
        }

        // Persist completed focus record atomically against shutdown cancellation before closing into break mode.
        await SaveOrUpdateFocusRecordAsync(record, CancellationToken.None).ConfigureAwait(false);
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
                record = BuildSessionRecordLocked(FocusSessionStatus.Completed, _plannedSeconds, DateTimeOffset.UtcNow);
                focusMins = _plannedSeconds / 60;
            }

            _activeFocusSessionId = 0;
            _lastCheckpointCompletedSeconds = 0;
            _isRunning = false;
            _isPaused = false;
            _isInPostFocusBreak = false;
            _remainingSeconds = 0;
        }

        if (record is not null)
        {
            await SaveOrUpdateFocusRecordAsync(record, ct).ConfigureAwait(false);
            await SendFocusNotificationAsync("Focus Session Complete", $"Completed {focusMins}m focus session.", ct).ConfigureAwait(false);
        }
        else
        {
            await SendFocusNotificationAsync("Break Complete", "Focus break finished. Ready when you are!", ct).ConfigureAwait(false);
        }

        NotifyStateChanged();
    }

    private void OnSettingsChanged(object? sender, UserSettings settings)
    {
        _showFocusNotifications = settings.ShowFocusNotifications;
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
        var normalizedExe = AppIdentityHelper.NormalizeExecutableName(app.ExecutableName, app.ExecutablePath);

        lock (_sync)
        {
            if (!_isRunning || _isPaused || _isInPostFocusBreak)
                return;

            if (!_blockedExes.Contains(normalizedExe) && !_blockedExes.Contains(app.ExecutableName))
                return;

            mode = _config.EnforcementMode;
            var now = DateTimeOffset.UtcNow;
            var cooldown = mode == FocusEnforcementMode.Strict ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);

            if (!_lastAlertByExe.TryGetValue(normalizedExe, out var last) || now - last >= cooldown)
            {
                _lastAlertByExe[normalizedExe] = now;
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
                if (shouldNotify && _showFocusNotifications)
                    _notificationService.ShowNotification("Focus Shield Active", msg, isWarning: true);
                NotifyStateChanged();
            }
        }
        else if (shouldNotify)
        {
            var msg = $"Soft-block reminder: {app.DisplayName} is on your focus list.";
            DistractionDetected?.Invoke(this, msg);
            if (_showFocusNotifications)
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

    private void OnSessionLockChanged(object? sender, bool isLocked) =>
        HandleSystemPause(isLockEvent: true, shouldPause: isLocked);

    private void OnPowerStateChanged(object? sender, bool isSuspended) =>
        HandleSystemPause(isLockEvent: false, shouldPause: isSuspended);

    private void HandleSystemPause(bool isLockEvent, bool shouldPause)
    {
        var changed = false;
        lock (_sync)
        {
            if (!_isRunning)
                return;

            var prevPaused = _isPaused;
            if (isLockEvent)
                _pausedByLock = shouldPause;
            else
                _pausedBySuspend = shouldPause;

            var nextPaused = _pausedByUser || _pausedByLock || _pausedBySuspend;
            if (prevPaused != nextPaused)
            {
                _isPaused = nextPaused;
                if (!nextPaused)
                    _lastTickMono = System.Diagnostics.Stopwatch.GetTimestamp();
                changed = true;
            }
        }

        if (changed)
            NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        if (!_disposed)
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
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0)
            return;

        _disposed = true;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _foregroundMonitor.ForegroundChanged -= OnForegroundChanged;
        if (_systemEventMonitor is not null)
        {
            _systemEventMonitor.SessionLockChanged -= OnSessionLockChanged;
            _systemEventMonitor.PowerStateChanged -= OnPowerStateChanged;
        }

        try
        {
            await StopFocusAsync(completed: false).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Lifecycle lock already torn down concurrently.
        }

        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
            disposableSettings.Dispose();

        try
        {
            _lifecycleLock.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }
}
