using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.SessionManager;

public sealed class UsageTrackingEngine : IUsageTracker
{
    private static readonly TimeSpan HealthyTickInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FallbackTickInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HealthyReconcileInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HookRecoveryRetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultFlushRetryBaseDelay = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan DefaultShutdownDeadline = TimeSpan.FromSeconds(5);
    private const int MaxFlushRetryAttempts = 3;

    private readonly IForegroundMonitor _foregroundMonitor;
    private readonly IIdleDetector _idleDetector;
    private readonly ISystemEventMonitor _systemEventMonitor;
    private readonly IUsageRepository _usageRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IWebsiteRepository? _websiteRepository;
    private readonly ISettingsService _settingsService;
    private readonly bool _ownsSettingsService;
    private readonly IInsightsService _insightsService;
    private readonly SessionRecoveryJournal? _recoveryJournal;
    private readonly TimeSpan _flushRetryBaseDelay;
    private readonly TimeSpan _shutdownDeadline;
    private readonly SessionTimeAccumulator _accumulator = new();
    private readonly ConcurrentDictionary<string, AppRecord> _appCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _evalChainSync = new();
    private readonly object _stopSync = new();

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _evalCancelCts;
    private Task? _loopTask;
    private Task _evalChain = Task.CompletedTask;
    private Task<FlushResult>? _inFlightStopTask;
    private Task? _disposeTask;
    private UserSettings _settings = new();
    private ForegroundAppInfo? _latestForeground;
    private long _lastFlushMono = Stopwatch.GetTimestamp();
    private long _lastReconcileMono = Stopwatch.GetTimestamp();
    private long _lastHookRetryMono = Stopwatch.GetTimestamp();
    private TrackingState _reportedState = TrackingState.Stopped;
    private FlushResult _lastFlushResult = new(FlushStatus.Empty, 0, 0, null);
    private int _consecutiveFlushFailures;
    private bool _hadMediaOrControllerKeepAlive;
    private bool _startupJournalPending;
    private bool _runtimeJournalActive;
    private (int Count, long TotalActiveSeconds, long TotalIdleSeconds, DateTimeOffset MaxEndUtc) _lastJournalSignature;
    private volatile bool _hookFaulted;
    private volatile bool _isLocked;
    private volatile bool _isSuspended;
    private volatile bool _isPaused;
    private volatile bool _isOnBreak;
    private DateTimeOffset? _breakEndsAtUtc;
    private volatile bool _stopping;
    private bool _started;
    private bool _hasEverStarted;
    private bool _resourcesAttached;
    private bool _foregroundStarted;
    private bool _systemMonitorStartedSeparately;
    private volatile bool _backgroundWorkUnsafeToDispose;
    private volatile bool _disposed;

    public UsageTrackingEngine(
        IForegroundMonitor foregroundMonitor,
        IIdleDetector idleDetector,
        ISystemEventMonitor systemEventMonitor,
        IUsageRepository usageRepository,
        ISettingsRepository settingsRepository,
        IInsightsService insightsService,
        ISettingsService? settingsService = null,
        IWebsiteRepository? websiteRepository = null,
        string? recoveryDirectory = null,
        TimeSpan? flushRetryBaseDelay = null,
        TimeSpan? shutdownDeadline = null)
    {
        _foregroundMonitor = foregroundMonitor;
        _idleDetector = idleDetector;
        _systemEventMonitor = systemEventMonitor;
        _usageRepository = usageRepository;
        _settingsRepository = settingsRepository;
        _insightsService = insightsService;
        _websiteRepository = websiteRepository;
        _flushRetryBaseDelay = flushRetryBaseDelay ?? DefaultFlushRetryBaseDelay;
        _shutdownDeadline = shutdownDeadline is TimeSpan sd && sd > TimeSpan.Zero ? sd : DefaultShutdownDeadline;
        var resolvedRecoveryDir = !string.IsNullOrWhiteSpace(recoveryDirectory)
            ? recoveryDirectory
            : usageRepository.DatabaseDirectory;
        _recoveryJournal = !string.IsNullOrWhiteSpace(resolvedRecoveryDir)
            ? new SessionRecoveryJournal(resolvedRecoveryDir)
            : null;
        if (settingsService is not null)
        {
            _settingsService = settingsService;
        }
        else
        {
            _settingsService = new SettingsService(settingsRepository);
            _ownsSettingsService = true;
        }
    }

    public TrackingState CurrentState => _reportedState;
    public ForegroundAppInfo? CurrentApp => _latestForeground;
    public bool IsPaused => _isPaused;
    public bool IsOnBreak => _isOnBreak;
    public DateTimeOffset? BreakEndsAtUtc => _isOnBreak ? _breakEndsAtUtc : null;
    public FlushResult LastFlushResult => _lastFlushResult;
    internal SemaphoreSlim StateLockForTest => _stateLock;
    internal bool UnsafeBackgroundWorkActiveForTest => _backgroundWorkUnsafeToDispose;

    public event EventHandler<TrackingState>? TrackingStateChanged;
    public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged;
    public event EventHandler? UsageDataFlushed;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started || _disposed || _loopTask is not null)
                return;

            _stopping = false;
            lock (_stopSync)
            {
                _inFlightStopTask = null;
            }
            _backgroundWorkUnsafeToDispose = false;
            var sameMonitorInstance = ReferenceEquals(_foregroundMonitor, _systemEventMonitor);
            try
            {
                await _usageRepository.InitializeAsync(ct).ConfigureAwait(false);
                var settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
                _settings = settings;
                _isPaused = !settings.TrackingEnabled;

                var existingApps = await _usageRepository.GetAllApplicationsAsync(ct).ConfigureAwait(false);
                foreach (var app in existingApps)
                {
                    _appCache[app.ExecutableName] = app;
                }

                await ReplayRecoveryJournalAsync(ct).ConfigureAwait(false);

                _settingsService.SettingsChanged += OnSettingsChanged;
                _foregroundMonitor.ForegroundChanged += OnForegroundChanged;
                _foregroundMonitor.HookFaulted += OnHookFaulted;
                _systemEventMonitor.SessionLockChanged += OnSessionLockChanged;
                _systemEventMonitor.PowerStateChanged += OnPowerStateChanged;
                _resourcesAttached = true;

                var startMono = Stopwatch.GetTimestamp();
                Volatile.Write(ref _lastFlushMono, startMono);
                Volatile.Write(ref _lastReconcileMono, startMono);

                if (!_foregroundMonitor.TryStart(out var hookError))
                {
                    _hookFaulted = true;
                    Volatile.Write(ref _lastHookRetryMono, startMono);
                    MindTrackLogger.Warning("Tracking", "EngineStart", $"Primary foreground hook unavailable ({hookError}); using reconciliation fallback.");
                }
                else
                {
                    _hookFaulted = false;
                    _foregroundStarted = true;
                }

                // When the same Win32EventHost implements both interfaces, TryStart already initialized (or reported fallback for) both.
                if (!sameMonitorInstance)
                {
                    _systemEventMonitor.Start();
                    _systemMonitorStartedSeparately = true;
                }

                _latestForeground = _foregroundMonitor.GetCurrentForegroundApp();
                _evalCancelCts?.Dispose();
                _evalCancelCts = new CancellationTokenSource();
                await EvaluateStateAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), ct).ConfigureAwait(false);

                _cts = new CancellationTokenSource();
                _loopTask = Task.Run(() => RunBackgroundLoopAsync(_cts.Token));
                _started = true;
                _hasEverStarted = true;
            }
            catch (Exception ex)
            {
                RollbackPartialStartUnsafe();
                if (ex is not OperationCanceledException)
                {
                    MindTrackLogger.Error("Tracking", "EngineStart", "Tracking engine initialization failed; partial resources rolled back.", ex);
                    UpdateReportedState(TrackingState.Error);
                }
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void RollbackPartialStartUnsafe()
    {
        _stopping = true;
        _started = false;

        if (_cts is not null)
        {
            try { _cts.Cancel(); } catch { /* Best-effort rollback cancellation. */ }
            _cts.Dispose();
            _cts = null;
        }
        _evalCancelCts?.Cancel();
        _evalCancelCts?.Dispose();
        _evalCancelCts = null;
        _loopTask = null;

        DetachTrackingEventsUnsafe();
        StopMonitorsUnsafe(forceStopForeground: false);
    }

    private void DetachTrackingEventsUnsafe()
    {
        if (!_resourcesAttached)
            return;

        _resourcesAttached = false;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _foregroundMonitor.ForegroundChanged -= OnForegroundChanged;
        _foregroundMonitor.HookFaulted -= OnHookFaulted;
        _systemEventMonitor.SessionLockChanged -= OnSessionLockChanged;
        _systemEventMonitor.PowerStateChanged -= OnPowerStateChanged;
    }

    private void StopMonitorsUnsafe(bool forceStopForeground)
    {
        if (forceStopForeground || _foregroundStarted || !ReferenceEquals(_foregroundMonitor, _systemEventMonitor))
        {
            try { _foregroundMonitor.Stop(); }
            catch (Exception ex) { MindTrackLogger.Warning("Tracking", "StopForeground", "Error stopping foreground monitor.", ex); }
            _foregroundStarted = false;
        }

        if (_systemMonitorStartedSeparately)
        {
            try { _systemEventMonitor.Stop(); }
            catch (Exception ex) { MindTrackLogger.Warning("Tracking", "StopSystem", "Error stopping system event monitor.", ex); }
            _systemMonitorStartedSeparately = false;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await StopWithResultAsync(ct).ConfigureAwait(false);
    }

    public Task<FlushResult> StopWithResultAsync(CancellationToken ct = default)
    {
        lock (_stopSync)
        {
            if (_inFlightStopTask is not null && !_inFlightStopTask.IsCompleted)
            {
                return JoinInFlightStopAsync(_inFlightStopTask, ct);
            }

            if (_disposed && !_hasEverStarted)
                return Task.FromResult(_lastFlushResult);

            var task = ExecuteStopWithDeadlineAsync(ct);
            _inFlightStopTask = task;
            return task;
        }
    }

    private async Task<FlushResult> JoinInFlightStopAsync(Task<FlushResult> existingStopTask, CancellationToken ct)
    {
        try
        {
            if (ct.CanBeCanceled)
                return await existingStopTask.WaitAsync(ct).ConfigureAwait(false);
            return await existingStopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new FlushResult(FlushStatus.Canceled, 0, 0, "Concurrent stop wait canceled while shutdown remained in progress.");
        }
    }

    private async Task<FlushResult> ExecuteStopWithDeadlineAsync(CancellationToken ct)
    {
        var startMono = Stopwatch.GetTimestamp();
        TimeSpan RemainingBudget()
        {
            var rem = _shutdownDeadline - Stopwatch.GetElapsedTime(startMono);
            return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
        }

        var lifecycleBudget = RemainingBudget();
        var acquiredLifecycle = await _lifecycleLock.WaitAsync(lifecycleBudget, CancellationToken.None).ConfigureAwait(false);
        if (!acquiredLifecycle)
        {
            _backgroundWorkUnsafeToDispose = true;
            var recoverySnapshots = _accumulator.SnapshotAllPendingIncludingLiveForRecovery(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
            var lockTimeout = new FlushResult(FlushStatus.TimedOut, 0, 0, "Timed out waiting for lifecycle lock during shutdown.");
            if (recoverySnapshots.Count > 0)
                lockTimeout = PersistRuntimeFailureJournal(recoverySnapshots, lockTimeout);

            LogShutdownFailureAndDataLossRisk(lockTimeout, recoverySnapshots.Count);
            _lastFlushResult = lockTimeout;
            UpdateReportedState(TrackingState.Error);
            return lockTimeout;
        }

        try
        {
            if (!_started && !_resourcesAttached && !_foregroundStarted && !_systemMonitorStartedSeparately && _loopTask is null && _cts is null)
            {
                if (!_hasEverStarted)
                {
                    UpdateReportedState(TrackingState.Stopped);
                    _lastFlushResult = new FlushResult(FlushStatus.Empty, 0, 0, null);
                }
                return _lastFlushResult;
            }

            var wasStarted = _started;
            _stopping = true;
            _started = false;
            DetachTrackingEventsUnsafe();

            var loopCts = _cts;
            var loopTask = _loopTask;
            var evalCancelCts = _evalCancelCts;

            if (loopCts is not null)
            {
                try { await loopCts.CancelAsync().ConfigureAwait(false); } catch { /* Best-effort cancellation. */ }
            }
            if (evalCancelCts is not null)
            {
                try { await evalCancelCts.CancelAsync().ConfigureAwait(false); } catch { /* Best-effort cancellation. */ }
            }

            Task pendingEval;
            lock (_evalChainSync)
            {
                pendingEval = _evalChain;
            }

            // Reserve dedicated budget so closure/flush/journaling always execute even if loop or eval stalls.
            var minPersistReserve = TimeSpan.FromMilliseconds(Math.Clamp(_shutdownDeadline.TotalMilliseconds * 0.35, 60, 1500));
            var remBeforeSettle = RemainingBudget();
            var settleBudget = remBeforeSettle > minPersistReserve ? remBeforeSettle - minPersistReserve : TimeSpan.Zero;

            var settleStart = Stopwatch.GetTimestamp();
            var loopOutcome = await WaitForBackgroundTaskAsync(loopTask, settleBudget, ct).ConfigureAwait(false);
            if (loopOutcome == BackgroundWaitOutcome.Completed)
            {
                try { loopCts?.Dispose(); } catch { /* ignore */ }
                _cts = null;
                _loopTask = null;
            }
            else
            {
                _backgroundWorkUnsafeToDispose = true;
            }

            var settleUsed = Stopwatch.GetElapsedTime(settleStart);
            var evalBudget = settleBudget > settleUsed ? settleBudget - settleUsed : TimeSpan.Zero;
            var evalOutcome = await WaitForBackgroundTaskAsync(pendingEval, evalBudget, ct).ConfigureAwait(false);
            if (evalOutcome == BackgroundWaitOutcome.Completed)
            {
                try { evalCancelCts?.Dispose(); } catch { /* ignore */ }
                _evalCancelCts = null;
            }
            else
            {
                _backgroundWorkUnsafeToDispose = true;
            }

            StopMonitorsUnsafe(forceStopForeground: wasStarted);

            var flushResult = new FlushResult(FlushStatus.Empty, 0, 0, null);
            if (wasStarted)
            {
                var remAfterMonitors = RemainingBudget();
                var stateWaitBudget = remAfterMonitors > minPersistReserve
                    ? remAfterMonitors - (minPersistReserve / 2)
                    : TimeSpan.FromMilliseconds(Math.Min(150, Math.Max(20, remAfterMonitors.TotalMilliseconds / 2)));

                // Always allow fast state lock wait regardless of external CancellationToken so clean closure is attempted.
                var acquiredStateLock = await _stateLock.WaitAsync(stateWaitBudget, CancellationToken.None).ConfigureAwait(false);
                if (!acquiredStateLock)
                    _backgroundWorkUnsafeToDispose = true;

                if (!acquiredStateLock || evalOutcome != BackgroundWaitOutcome.Completed)
                {
                    if (acquiredStateLock)
                        _stateLock.Release();

                    var incompleteReason = !acquiredStateLock
                        ? "Timed out waiting for _stateLock during shutdown; final active-session closure could not be guaranteed."
                        : "Background evaluation did not finish before shutdown deadline; final active-session closure could not be guaranteed.";

                    var recoverySnapshots = _accumulator.SnapshotAllPendingIncludingLiveForRecovery(
                        DateTimeOffset.UtcNow,
                        Stopwatch.GetTimestamp(),
                        SessionEndReason.Shutdown);

                    var incompleteStatus = (evalOutcome == BackgroundWaitOutcome.Canceled && ct.IsCancellationRequested && acquiredStateLock)
                        ? FlushStatus.Canceled
                        : FlushStatus.IncompleteClosure;

                    flushResult = new FlushResult(incompleteStatus, 0, 0, incompleteReason, JournaledToDisk: false);
                    if (recoverySnapshots.Count > 0)
                        flushResult = PersistRuntimeFailureJournal(recoverySnapshots, flushResult);

                    LogShutdownFailureAndDataLossRisk(flushResult, recoverySnapshots.Count);
                    _lastFlushResult = flushResult;
                    UpdateReportedState(TrackingState.Error);
                    return flushResult;
                }

                try
                {
                    _accumulator.ForceCloseCurrent(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), SessionEndReason.Shutdown);
                }
                finally
                {
                    _stateLock.Release();
                }

                var flushBudget = RemainingBudget();
                if (flushBudget < TimeSpan.FromMilliseconds(25))
                    flushBudget = TimeSpan.FromMilliseconds(25);

                flushResult = await FlushPendingWithDeadlineAsync(flushBudget, ct).ConfigureAwait(false);
                if (!flushResult.IsSuccess)
                {
                    var remaining = _accumulator.SnapshotAllPendingIncludingLiveForRecovery(
                        DateTimeOffset.UtcNow,
                        Stopwatch.GetTimestamp(),
                        SessionEndReason.Shutdown);

                    if (!flushResult.JournaledToDisk &&
                        flushResult.Status is FlushStatus.Canceled or FlushStatus.TimedOut &&
                        remaining.Count > 0)
                    {
                        flushResult = PersistRuntimeFailureJournal(remaining, flushResult);
                    }

                    LogShutdownFailureAndDataLossRisk(flushResult, remaining.Count);
                    _lastFlushResult = flushResult;
                    UpdateReportedState(TrackingState.Error);
                    return flushResult;
                }
            }

            if (loopOutcome != BackgroundWaitOutcome.Completed)
            {
                var unclosedMsg = loopOutcome == BackgroundWaitOutcome.Canceled
                    ? "Background tracking loop was canceled before terminating cleanly."
                    : "Background tracking loop exceeded the shutdown deadline.";
                flushResult = new FlushResult(
                    loopOutcome == BackgroundWaitOutcome.Canceled ? FlushStatus.Canceled : FlushStatus.TimedOut,
                    flushResult.PersistedCount,
                    flushResult.AttemptCount,
                    unclosedMsg,
                    flushResult.JournaledToDisk);
                _lastFlushResult = flushResult;
                UpdateReportedState(TrackingState.Error);
                return flushResult;
            }

            _lastFlushResult = flushResult;
            UpdateReportedState(TrackingState.Stopped);
            return flushResult;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static void LogShutdownFailureAndDataLossRisk(FlushResult result, int pendingSliceCount)
    {
        if (result.JournaledToDisk)
        {
            MindTrackLogger.Error(
                "Tracking",
                "ShutdownPersistence",
                $"Shutdown finished with {result.Status} ({result.ErrorMessage}); preserved {pendingSliceCount} pending session slice(s) in durable recovery journal.");
        }
        else if (pendingSliceCount > 0)
        {
            MindTrackLogger.Error(
                "Tracking",
                "ShutdownDataLossRisk",
                $"CRITICAL DATA LOSS RISK: Shutdown database persistence ({result.Status}: {result.ErrorMessage}) AND recovery journaling both failed; {pendingSliceCount} pending slice(s) could not be saved to disk.");
        }
        else
        {
            MindTrackLogger.Error(
                "Tracking",
                "ShutdownPersistence",
                $"Shutdown completed with explicit failure {result.Status}: {result.ErrorMessage}");
        }
    }

    private enum BackgroundWaitOutcome { Completed, TimedOut, Canceled }

    private static async Task<BackgroundWaitOutcome> WaitForBackgroundTaskAsync(
        Task? task,
        TimeSpan timeout,
        CancellationToken callerCt)
    {
        if (task is null || task.IsCompleted)
            return BackgroundWaitOutcome.Completed;

        // If caller token is already canceled, give already-signaled loop cancellation a brief 50ms grace window
        // so normal tasks exit cleanly rather than reporting false timeouts.
        var effectiveWait = callerCt.IsCancellationRequested
            ? (timeout < TimeSpan.FromMilliseconds(50) ? timeout : TimeSpan.FromMilliseconds(50))
            : timeout;

        if (effectiveWait <= TimeSpan.Zero)
            return callerCt.IsCancellationRequested ? BackgroundWaitOutcome.Canceled : BackgroundWaitOutcome.TimedOut;

        try
        {
            if (callerCt.IsCancellationRequested)
            {
                await task.WaitAsync(effectiveWait).ConfigureAwait(false);
                return BackgroundWaitOutcome.Completed;
            }

            using var timeoutCts = new CancellationTokenSource(effectiveWait);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, callerCt);
            await task.WaitAsync(linked.Token).ConfigureAwait(false);
            return BackgroundWaitOutcome.Completed;
        }
        catch (TimeoutException)
        {
            return task.IsCompleted ? BackgroundWaitOutcome.Completed : BackgroundWaitOutcome.Canceled;
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            return task.IsCompleted ? BackgroundWaitOutcome.Completed : BackgroundWaitOutcome.Canceled;
        }
        catch (OperationCanceledException)
        {
            return task.IsCompleted ? BackgroundWaitOutcome.Completed : BackgroundWaitOutcome.TimedOut;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "ShutdownWait", "Background tracking task faulted while draining for shutdown.", ex);
            return BackgroundWaitOutcome.Completed;
        }
    }

    public async Task PauseAsync(CancellationToken ct = default)
    {
        _isPaused = true;
        var updated = await _settingsService.UpdateAsync(s => s.TrackingEnabled = false, ct).ConfigureAwait(false);
        _settings = updated;
        await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: false, appOverride: null, flushImmediately: true, bypassStoppingCheck: false).ConfigureAwait(false);
    }

    public async Task ResumeAsync(CancellationToken ct = default)
    {
        _isPaused = false;
        _isOnBreak = false;
        _breakEndsAtUtc = null;
        var updated = await _settingsService.UpdateAsync(s => s.TrackingEnabled = true, ct).ConfigureAwait(false);
        _settings = updated;
        var fg = _foregroundMonitor.GetCurrentForegroundApp();
        await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: fg, flushImmediately: false, bypassStoppingCheck: false).ConfigureAwait(false);
    }

    public async Task PauseForMaintenanceAsync(CancellationToken ct = default)
    {
        _isPaused = true;
        await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: false, appOverride: null, flushImmediately: true, bypassStoppingCheck: false).ConfigureAwait(false);
    }

    public async Task ResumeFromMaintenanceAsync(CancellationToken ct = default)
    {
        var current = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
        _settings = current;
        _isPaused = !current.TrackingEnabled;
        if (_isPaused)
            return;

        var fg = _foregroundMonitor.GetCurrentForegroundApp();
        await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: fg, flushImmediately: false, bypassStoppingCheck: false).ConfigureAwait(false);
    }

    public async Task StartBreakAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var safeDuration = duration < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : duration;
        _breakEndsAtUtc = DateTimeOffset.UtcNow + safeDuration;
        _isOnBreak = true;
        await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: false, appOverride: null, flushImmediately: true, bypassStoppingCheck: false).ConfigureAwait(false);
    }

    public async Task EndBreakAsync(CancellationToken ct = default)
    {
        if (!_isOnBreak && _breakEndsAtUtc is null)
            return;

        _isOnBreak = false;
        _breakEndsAtUtc = null;
        var fg = _foregroundMonitor.GetCurrentForegroundApp();
        await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: fg, flushImmediately: false, bypassStoppingCheck: false).ConfigureAwait(false);
    }

    public async Task ResetTrackedStateAfterHistoryDeleteAsync(CancellationToken ct = default)
    {
        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stateLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _accumulator.ResetAll();
                _appCache.Clear();
            }
            finally
            {
                _stateLock.Release();
            }
        }
        finally
        {
            _flushLock.Release();
        }

        if (_started && !_stopping && !_disposed)
        {
            var fg = _foregroundMonitor.GetCurrentForegroundApp();
            await EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: fg, flushImmediately: false, bypassStoppingCheck: false).ConfigureAwait(false);
        }
    }

    public void ReloadSettings(UserSettings settings)
    {
        _settings = settings;
        _isPaused = !settings.TrackingEnabled;
        _ = EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: false, appOverride: null, flushImmediately: false, bypassStoppingCheck: false);
    }

    private void OnSettingsChanged(object? sender, UserSettings settings)
    {
        ReloadSettings(settings);
    }

    public void InvalidateAppCache()
    {
        _appCache.Clear();
    }

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        var result = await FlushPendingWithResultAsync(ct).ConfigureAwait(false);
        if (result.Status == FlushStatus.Canceled && ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    public Task<FlushResult> FlushPendingWithResultAsync(CancellationToken ct = default) =>
        FlushPendingWithDeadlineAsync(TimeSpan.MaxValue, ct);

    private async Task<FlushResult> FlushPendingWithDeadlineAsync(TimeSpan timeoutBudget, CancellationToken callerCt)
    {
        if (callerCt.IsCancellationRequested)
        {
            var canceled = new FlushResult(FlushStatus.Canceled, 0, 0, "Cancellation requested.");
            _lastFlushResult = canceled;
            return canceled;
        }

        if (timeoutBudget <= TimeSpan.Zero)
        {
            var timedOut = new FlushResult(FlushStatus.TimedOut, 0, 0, "Shutdown persistence deadline exceeded before flush.");
            _lastFlushResult = timedOut;
            return timedOut;
        }

        var hasTimeout = timeoutBudget != TimeSpan.MaxValue;
        using var deadlineCts = hasTimeout ? new CancellationTokenSource(timeoutBudget) : null;
        using var linkedCts = hasTimeout
            ? CancellationTokenSource.CreateLinkedTokenSource(callerCt, deadlineCts!.Token)
            : null;
        var effectiveCt = linkedCts?.Token ?? callerCt;
        var flushStartMono = Stopwatch.GetTimestamp();

        TimeSpan RemainingFlushBudget()
        {
            if (!hasTimeout) return TimeSpan.MaxValue;
            var rem = timeoutBudget - Stopwatch.GetElapsedTime(flushStartMono);
            return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
        }

        try
        {
            await _flushLock.WaitAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            var canceled = new FlushResult(FlushStatus.Canceled, 0, 0, "Flush lock wait canceled.");
            _lastFlushResult = canceled;
            return canceled;
        }
        catch (OperationCanceledException)
        {
            _backgroundWorkUnsafeToDispose = true;
            var timedOut = new FlushResult(FlushStatus.TimedOut, 0, 0, "Timed out waiting for active flush lock during shutdown.");
            _lastFlushResult = timedOut;
            return timedOut;
        }

        try
        {
            if (_startupJournalPending)
            {
                try
                {
                    await ReplayRecoveryJournalAsync(effectiveCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
                {
                    var canceled = new FlushResult(FlushStatus.Canceled, 0, 0, "Recovery journal replay canceled.");
                    _lastFlushResult = canceled;
                    return canceled;
                }
                catch (OperationCanceledException)
                {
                    var timedOut = new FlushResult(FlushStatus.TimedOut, 0, 0, "Recovery journal replay timed out.");
                    _lastFlushResult = timedOut;
                    return timedOut;
                }
            }

            var items = _accumulator.SnapshotForFlush();
            if (items.Count == 0)
            {
                var empty = new FlushResult(FlushStatus.Empty, 0, 0, null);
                _lastFlushResult = empty;
                return empty;
            }

            var sessions = items.Select(i => i.Snapshot).ToList();
            Exception? lastException = null;
            var isTransient = true;

            for (var attempt = 1; attempt <= MaxFlushRetryAttempts; attempt++)
            {
                try
                {
                    effectiveCt.ThrowIfCancellationRequested();
                    var persistTask = _usageRepository.PersistSessionsBatchAsync(sessions, effectiveCt);
                    if (hasTimeout)
                    {
                        var stepRem = RemainingFlushBudget();
                        if (stepRem <= TimeSpan.Zero)
                            throw new TimeoutException("Shutdown persistence deadline expired.");
                        await persistTask.WaitAsync(stepRem, callerCt).ConfigureAwait(false);
                    }
                    else
                    {
                        await persistTask.ConfigureAwait(false);
                    }

                    _accumulator.MarkFlushed(items);
                    Volatile.Write(ref _lastFlushMono, Stopwatch.GetTimestamp());
                    if (_runtimeJournalActive && !_startupJournalPending)
                    {
                        _recoveryJournal?.RemoveAfterConfirmedPersist();
                        _runtimeJournalActive = false;
                        _lastJournalSignature = default;
                    }
                    var hadFlushFailure = _consecutiveFlushFailures > 0;
                    _consecutiveFlushFailures = 0;

                    if (hadFlushFailure && !_stopping && !_hookFaulted && !_isPaused && !_isOnBreak && !_isLocked && !_isSuspended)
                    {
                        var fg = _latestForeground;
                        var eval = _idleDetector.EvaluateIdle(
                            TimeSpan.FromSeconds(Math.Max(15, _settings.IdleThresholdSeconds)),
                            _settings.KeepActiveDuringMedia,
                            fg?.ProcessId ?? 0,
                            fg?.ExecutableName);
                        var recoveryState = eval.MeasurementUnavailable
                            ? TrackingState.Unknown
                            : (eval.IsIdle ? TrackingState.Idle : TrackingState.Active);
                        UpdateReportedState(recoveryState);
                    }

                    var okResult = new FlushResult(FlushStatus.Persisted, sessions.Count, attempt, null);
                    _lastFlushResult = okResult;
                    UsageDataFlushed?.Invoke(this, EventArgs.Empty);
                    return okResult;
                }
                catch (TimeoutException)
                {
                    _backgroundWorkUnsafeToDispose = true;
                    var timedOut = new FlushResult(FlushStatus.TimedOut, 0, attempt, "Database persistence timed out past shutdown deadline.");
                    timedOut = PersistRuntimeFailureJournal(sessions, timedOut);
                    _lastFlushResult = timedOut;
                    return timedOut;
                }
                catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
                {
                    var canceled = new FlushResult(FlushStatus.Canceled, 0, attempt, "Flush canceled.");
                    _lastFlushResult = canceled;
                    return canceled;
                }
                catch (OperationCanceledException)
                {
                    var timedOut = new FlushResult(FlushStatus.TimedOut, 0, attempt, "Database persistence timed out past shutdown deadline.");
                    timedOut = PersistRuntimeFailureJournal(sessions, timedOut);
                    _lastFlushResult = timedOut;
                    return timedOut;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    isTransient = IsTransientPersistenceException(ex);
                    MindTrackLogger.Error(
                        "Tracking",
                        "DatabaseFlush",
                        $"Batch flush failed on attempt {attempt}/{MaxFlushRetryAttempts} ({(isTransient ? "transient" : "permanent")}).",
                        ex);

                    if (!isTransient || attempt >= MaxFlushRetryAttempts)
                    {
                        _consecutiveFlushFailures++;
                        var failStatus = isTransient ? FlushStatus.TransientFailure : FlushStatus.PermanentFailure;
                        UpdateReportedState(!isTransient || _consecutiveFlushFailures >= 3 ? TrackingState.Error : TrackingState.Recovering);
                        var failResult = new FlushResult(failStatus, 0, attempt, ex.Message);
                        failResult = PersistRuntimeFailureJournal(sessions, failResult);
                        _lastFlushResult = failResult;
                        return failResult;
                    }

                    UpdateReportedState(TrackingState.Recovering);
                    if (_flushRetryBaseDelay > TimeSpan.Zero)
                    {
                        var rawDelayMs = Math.Min(2000, _flushRetryBaseDelay.TotalMilliseconds * (1 << (attempt - 1)));
                        var delaySpan = TimeSpan.FromMilliseconds(rawDelayMs);
                        if (hasTimeout)
                        {
                            var rem = RemainingFlushBudget();
                            if (rem <= TimeSpan.Zero)
                            {
                                var timedOut = new FlushResult(FlushStatus.TimedOut, 0, attempt, "Shutdown deadline reached before retry.");
                                timedOut = PersistRuntimeFailureJournal(sessions, timedOut);
                                _lastFlushResult = timedOut;
                                return timedOut;
                            }
                            if (delaySpan > rem)
                                delaySpan = rem;
                        }

                        try
                        {
                            await Task.Delay(delaySpan, effectiveCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
                        {
                            var canceled = new FlushResult(FlushStatus.Canceled, 0, attempt, "Flush retry canceled.");
                            _lastFlushResult = canceled;
                            return canceled;
                        }
                        catch (OperationCanceledException)
                        {
                            var timedOut = new FlushResult(FlushStatus.TimedOut, 0, attempt, "Shutdown deadline reached during retry backoff.");
                            timedOut = PersistRuntimeFailureJournal(sessions, timedOut);
                            _lastFlushResult = timedOut;
                            return timedOut;
                        }
                    }
                }
            }

            var fallbackFail = new FlushResult(
                isTransient ? FlushStatus.TransientFailure : FlushStatus.PermanentFailure,
                0,
                MaxFlushRetryAttempts,
                lastException?.Message ?? "Flush failed.");
            fallbackFail = PersistRuntimeFailureJournal(sessions, fallbackFail);
            _lastFlushResult = fallbackFail;
            return fallbackFail;
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private FlushResult PersistRuntimeFailureJournal(IReadOnlyList<UsageSession> sessions, FlushResult baseResult)
    {
        if (sessions.Count == 0 || _recoveryJournal is null)
            return baseResult with { JournaledToDisk = false };

        var maxEndUtc = sessions.Max(s => s.EndUtc);
        var signature = (
            sessions.Count,
            sessions.Sum(s => (long)s.ActiveSeconds),
            sessions.Sum(s => (long)s.IdleSeconds),
            maxEndUtc);

        if (_runtimeJournalActive && !_startupJournalPending && signature == _lastJournalSignature && _recoveryJournal.Exists)
        {
            return baseResult with { JournaledToDisk = true };
        }

        // Generation-based journal safely merges any committed prior generation with these pending slices
        // while keeping the prior generation intact if staging, promotion, or manifest commit fails.
        var writeResult = _recoveryJournal.TryWriteAtomicWithResult(sessions);
        if (writeResult.Success)
        {
            _runtimeJournalActive = true;
            _lastJournalSignature = signature;
            MindTrackLogger.Warning(
                "Tracking",
                "RuntimeJournal",
                $"Database flush failed; preserved {writeResult.SavedEntries} session slice(s) in recovery journal.");
            return baseResult with { JournaledToDisk = true };
        }

        var detail = writeResult.ErrorMessage ?? "Recovery journal write failed.";
        MindTrackLogger.Error("Tracking", "RuntimeJournal", $"Database flush failed and recovery journal write failed: {detail}");
        return baseResult with
        {
            JournaledToDisk = false,
            ErrorMessage = string.IsNullOrWhiteSpace(baseResult.ErrorMessage)
                ? detail
                : $"{baseResult.ErrorMessage} (Journal: {detail})"
        };
    }

    private async Task ReplayRecoveryJournalAsync(CancellationToken ct)
    {
        if (_recoveryJournal is null || !_recoveryJournal.Exists)
        {
            _startupJournalPending = false;
            return;
        }

        _startupJournalPending = true;
        var (entries, preservedInvalid) = _recoveryJournal.LoadForRecovery();
        if (entries.Count == 0)
        {
            _startupJournalPending = _recoveryJournal.Exists;
            if (preservedInvalid)
                MindTrackLogger.Warning("Tracking", "RecoveryReplay", "Recovery journal contained no valid entries; corrupt file preserved.");
            return;
        }

        try
        {
            var resolvedByExe = new Dictionary<string, AppRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (!resolvedByExe.ContainsKey(entry.ExecutableName))
                {
                    if (_appCache.TryGetValue(entry.ExecutableName, out var cached))
                    {
                        resolvedByExe[entry.ExecutableName] = cached;
                    }
                    else
                    {
                        var cat = entry.Category != AppCategory.Neutral
                            ? entry.Category
                            : AppCategorizer.GetDefaultCategory(entry.ExecutableName);
                        var app = await _usageRepository.UpsertApplicationAsync(
                            entry.ExecutableName,
                            entry.DisplayName,
                            entry.ExecutablePath,
                            cat,
                            entry.EndUtc,
                            ct).ConfigureAwait(false);
                        _appCache[app.ExecutableName] = app;
                        resolvedByExe[entry.ExecutableName] = app;
                    }
                }
            }

            var sessions = entries
                .Where(e => resolvedByExe.ContainsKey(e.ExecutableName))
                .Select(e =>
                {
                    var app = resolvedByExe[e.ExecutableName];
                    return new UsageSession
                    {
                        SessionGroupId = e.SessionGroupId,
                        AppId = app.Id,
                        ExecutableName = app.ExecutableName,
                        DisplayName = app.DisplayName,
                        ExecutablePath = app.ExecutablePath,
                        Category = app.Category,
                        StartUtc = e.StartUtc,
                        EndUtc = e.EndUtc,
                        LocalDate = e.LocalDate,
                        LocalHour = e.LocalHour,
                        ActiveSeconds = e.ActiveSeconds,
                        IdleSeconds = e.IdleSeconds,
                        EndReason = e.EndReason,
                        AllowMetricOverwrite = e.AllowMetricOverwrite
                    };
                })
                .ToList();

            if (sessions.Count > 0)
            {
                await _usageRepository.PersistSessionsBatchAsync(sessions, ct).ConfigureAwait(false);
                _recoveryJournal.RemoveAfterConfirmedPersist();
                _startupJournalPending = false;
                MindTrackLogger.Info("Tracking", "RecoveryReplay", $"Recovered {sessions.Count} session slice(s) from recovery journal.");
            }
            else
            {
                _startupJournalPending = _recoveryJournal.Exists;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Tracking", "RecoveryReplay", "Failed replaying shutdown recovery journal; journal preserved on disk.", ex);
        }
    }

    private static bool IsTransientPersistenceException(Exception ex)
    {
        if (ex is DbException dbEx)
        {
            var codeProp = dbEx.GetType().GetProperty("SqliteErrorCode");
            var sqliteCode = codeProp?.GetValue(dbEx) is int c ? c : dbEx.ErrorCode;
            // SQLITE_FULL (13), SQLITE_READONLY (8), SQLITE_CORRUPT (11), SQLITE_CANTOPEN (14), SQLITE_AUTH (23), SQLITE_NOTADB (26) are permanent.
            return sqliteCode is not (8 or 11 or 13 or 14 or 23 or 26);
        }

        if (ex is IOException ioEx)
        {
            const int hrDiskFull = unchecked((int)0x80070070);
            const int hrHandleDiskFull = unchecked((int)0x80070027);
            if (ioEx.HResult == hrDiskFull || ioEx.HResult == hrHandleDiskFull)
                return false;
            return true;
        }

        if (ex is UnauthorizedAccessException or NotSupportedException or ArgumentException)
            return false;

        return true;
    }

    public async Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default)
    {
        var todayRows = await _usageRepository.GetDailyUsageAsync(date, ct).ConfigureAwait(false);
        var yesterday = date.AddDays(-1);
        var yesterdayRows = await _usageRepository.GetDailyUsageAsync(yesterday, ct).ConfigureAwait(false);
        var hourlyRows = await _usageRepository.GetHourlyActivityAsync(date, ct).ConfigureAwait(false);
        var focusSummary = await _usageRepository.GetFocusSummaryAsync(date, ct).ConfigureAwait(false);
        var allApps = await _usageRepository.GetAllApplicationsAsync(ct).ConfigureAwait(false);

        var appById = allApps.ToDictionary(a => a.Id);
        var liveDeltas = _accumulator.GetUnflushedLiveDeltas(date);

        var mergedApps = new Dictionary<long, DailyUsageSummary>();
        foreach (var row in todayRows)
        {
            mergedApps[row.AppId] = new DailyUsageSummary
            {
                LocalDate = row.LocalDate,
                AppId = row.AppId,
                ExecutableName = row.ExecutableName,
                DisplayName = row.DisplayName,
                ExecutablePath = row.ExecutablePath,
                Category = appById.TryGetValue(row.AppId, out var app) ? app.Category : row.Category,
                TotalActiveSeconds = row.TotalActiveSeconds,
                TotalIdleSeconds = row.TotalIdleSeconds,
                SessionCount = row.SessionCount,
                LongestSessionSeconds = row.LongestSessionSeconds,
                LastUsedUtc = row.LastUsedUtc
            };
        }

        var hourlyActive = hourlyRows.Select(h => h.ActiveSeconds).ToArray();
        var hourlyIdle = hourlyRows.Select(h => h.IdleSeconds).ToArray();

        foreach (var delta in liveDeltas)
        {
            if (appById.TryGetValue(delta.AppId, out var appRecord) && appRecord.IsExcluded)
                continue;

            if (!mergedApps.TryGetValue(delta.AppId, out var summary))
            {
                summary = new DailyUsageSummary
                {
                    LocalDate = delta.LocalDate,
                    AppId = delta.AppId,
                    ExecutableName = delta.ExecutableName,
                    DisplayName = delta.DisplayName,
                    ExecutablePath = delta.ExecutablePath,
                    Category = delta.Category,
                    SessionCount = 1,
                    LastUsedUtc = delta.EndUtc
                };
                mergedApps[delta.AppId] = summary;
            }

            summary.TotalActiveSeconds = Math.Max(0, summary.TotalActiveSeconds + delta.ActiveSeconds);
            summary.TotalIdleSeconds = Math.Max(0, summary.TotalIdleSeconds + delta.IdleSeconds);
            if (delta.EndUtc > summary.LastUsedUtc)
                summary.LastUsedUtc = delta.EndUtc;

            if (delta.LocalHour is >= 0 and < 24)
            {
                hourlyActive[delta.LocalHour] = Math.Max(0, hourlyActive[delta.LocalHour] + delta.ActiveSeconds);
                hourlyIdle[delta.LocalHour] = Math.Max(0, hourlyIdle[delta.LocalHour] + delta.IdleSeconds);
            }
        }

        var totalActive = mergedApps.Values.Sum(x => x.TotalActiveSeconds);
        var totalIdle = mergedApps.Values.Sum(x => x.TotalIdleSeconds);
        var yesterdayTotal = yesterdayRows.Sum(x => x.TotalActiveSeconds);
        var hasYesterday = yesterdayRows.Count > 0;
        var yesterdayByApp = yesterdayRows.ToDictionary(r => r.AppId, r => r.TotalActiveSeconds);

        long prod = 0, ent = 0, soc = 0, neu = 0, gam = 0, edu = 0, comm = 0;
        foreach (var item in mergedApps.Values)
        {
            switch (item.Category)
            {
                case AppCategory.Productive: prod += item.TotalActiveSeconds; break;
                case AppCategory.Entertainment: ent += item.TotalActiveSeconds; break;
                case AppCategory.Social: soc += item.TotalActiveSeconds; break;
                case AppCategory.Gaming: gam += item.TotalActiveSeconds; break;
                case AppCategory.Education: edu += item.TotalActiveSeconds; break;
                case AppCategory.Communication: comm += item.TotalActiveSeconds; break;
                default: neu += item.TotalActiveSeconds; break;
            }
        }

        // Refine uncategorized browser Neutral time using known website domain categories when available (preserving exact total active time).
        if (_websiteRepository is not null && neu > 0)
        {
            var neutralBrowserPool = mergedApps.Values
                .Where(a => !appById.TryGetValue(a.AppId, out var r) || (!r.IsCategoryUserAssigned && r.Category == AppCategory.Neutral))
                .Where(a => a.ExecutableName is "chrome.exe" or "msedge.exe" or "firefox.exe" or "brave.exe" or "arc.exe" or "opera.exe")
                .Sum(a => a.TotalActiveSeconds);

            var reassignBudget = Math.Min(neu, neutralBrowserPool);
            if (reassignBudget > 0)
            {
                var siteRows = await _websiteRepository.GetDailyWebsiteUsageAsync(date, ct).ConfigureAwait(false);
                var categorizedSiteRows = siteRows
                    .Where(s => s.Category != AppCategory.Neutral && s.TotalActiveSeconds > 0)
                    .ToList();
                var totalCategorizedSiteSec = categorizedSiteRows.Sum(s => s.TotalActiveSeconds);
                if (totalCategorizedSiteSec > 0)
                {
                    var scale = totalCategorizedSiteSec > reassignBudget
                        ? (double)reassignBudget / totalCategorizedSiteSec
                        : 1.0;
                    long shiftedTotal = 0;
                    foreach (var s in categorizedSiteRows)
                    {
                        var addSec = (long)Math.Floor(s.TotalActiveSeconds * scale);
                        if (addSec <= 0 || shiftedTotal >= reassignBudget)
                            continue;
                        if (shiftedTotal + addSec > reassignBudget)
                            addSec = reassignBudget - shiftedTotal;

                        shiftedTotal += addSec;
                        switch (s.Category)
                        {
                            case AppCategory.Productive: prod += addSec; break;
                            case AppCategory.Entertainment: ent += addSec; break;
                            case AppCategory.Social: soc += addSec; break;
                            case AppCategory.Gaming: gam += addSec; break;
                            case AppCategory.Education: edu += addSec; break;
                            case AppCategory.Communication: comm += addSec; break;
                        }
                    }
                    neu -= shiftedTotal;
                }
            }
        }

        var topApps = mergedApps.Values
            .Where(a => a.TotalActiveSeconds > 0)
            .OrderByDescending(a => a.TotalActiveSeconds)
            .Take(5)
            .Select(a =>
            {
                var pct = totalActive > 0 ? (double)a.TotalActiveSeconds / totalActive * 100.0 : 0.0;
                var yestSec = yesterdayByApp.GetValueOrDefault(a.AppId, 0);
                return new TopAppUsageItem(
                    a.AppId,
                    a.ExecutableName,
                    a.DisplayName,
                    a.ExecutablePath,
                    a.Category,
                    a.TotalActiveSeconds,
                    pct,
                    yestSec,
                    hasYesterday);
            })
            .ToList();

        var hourlyPoints = new HourlyActivityPoint[24];
        for (var h = 0; h < 24; h++)
        {
            hourlyPoints[h] = new HourlyActivityPoint(h, hourlyActive[h], hourlyIdle[h]);
        }

        var snapshot = new DashboardSnapshot
        {
            Date = date,
            TotalActiveSeconds = totalActive,
            TotalIdleSeconds = totalIdle,
            YesterdayActiveSeconds = yesterdayTotal,
            HasYesterdayData = hasYesterday,
            DailyGoalSeconds = Math.Max(60, _settings.DailyGoalMinutes * 60L),
            ProductiveSeconds = prod,
            EntertainmentSeconds = ent,
            SocialSeconds = soc,
            NeutralSeconds = neu,
            GamingSeconds = gam,
            EducationSeconds = edu,
            CommunicationSeconds = comm,
            TopApplications = topApps,
            HourlyActivity = hourlyPoints,
            FocusSummary = new FocusSummarySnapshot(
                focusSummary.CompletedSessions,
                focusSummary.TotalFocusedSeconds,
                focusSummary.CurrentStreakDays,
                Math.Max(60, _settings.DailyFocusGoalMinutes * 60L)),
            CurrentForegroundApp = _latestForeground,
            TrackingState = CurrentState,
            GeneratedAtUtc = DateTimeOffset.UtcNow
        };

        var insights = _insightsService.GenerateDashboardInsights(snapshot);
        return new DashboardSnapshot
        {
            Date = snapshot.Date,
            TotalActiveSeconds = snapshot.TotalActiveSeconds,
            TotalIdleSeconds = snapshot.TotalIdleSeconds,
            YesterdayActiveSeconds = snapshot.YesterdayActiveSeconds,
            HasYesterdayData = snapshot.HasYesterdayData,
            DailyGoalSeconds = snapshot.DailyGoalSeconds,
            ProductiveSeconds = snapshot.ProductiveSeconds,
            EntertainmentSeconds = snapshot.EntertainmentSeconds,
            SocialSeconds = snapshot.SocialSeconds,
            NeutralSeconds = snapshot.NeutralSeconds,
            GamingSeconds = snapshot.GamingSeconds,
            EducationSeconds = snapshot.EducationSeconds,
            CommunicationSeconds = snapshot.CommunicationSeconds,
            TopApplications = snapshot.TopApplications,
            HourlyActivity = snapshot.HourlyActivity,
            FocusSummary = snapshot.FocusSummary,
            SmartInsights = insights,
            CurrentForegroundApp = snapshot.CurrentForegroundApp,
            TrackingState = snapshot.TrackingState,
            GeneratedAtUtc = snapshot.GeneratedAtUtc
        };
    }

    public async Task<long> GetTodayTotalActiveSecondsAsync(DateOnly date, CancellationToken ct = default)
    {
        var todayRows = await _usageRepository.GetDailyUsageAsync(date, ct).ConfigureAwait(false);
        var persisted = todayRows.Sum(r => r.TotalActiveSeconds);
        var live = _accumulator.GetUnflushedLiveDeltas(date).Sum(d => d.ActiveSeconds);
        return Math.Max(0, persisted + live);
    }

    public async Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default)
    {
        var rows = await _usageRepository.GetDailyUsageAsync(date, ct).ConfigureAwait(false);
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            map[row.ExecutableName] = map.GetValueOrDefault(row.ExecutableName) + row.TotalActiveSeconds;
        }

        var liveDeltas = _accumulator.GetUnflushedLiveDeltas(date);
        foreach (var delta in liveDeltas)
        {
            map[delta.ExecutableName] = Math.Max(0, map.GetValueOrDefault(delta.ExecutableName) + delta.ActiveSeconds);
        }

        return map;
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = _hookFaulted || !_foregroundMonitor.IsHookActive
                ? FallbackTickInterval
                : HealthyTickInterval;

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await RunBackgroundStepAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                MindTrackLogger.Error("Tracking", "BackgroundLoop", "Error in tracking heartbeat loop.", ex);
                UpdateReportedState(TrackingState.Recovering);
            }
        }
    }

    internal async Task RunBackgroundStepAsync(DateTimeOffset wallNow, long monoNow, CancellationToken ct = default)
    {
        if (!_foregroundMonitor.IsHookActive && !_hookFaulted)
        {
            _hookFaulted = true;
            Volatile.Write(ref _lastHookRetryMono, monoNow);
            MindTrackLogger.Warning("Tracking", "HookMonitor", "Foreground hook reported inactive; switching to reconciliation recovery mode.");
        }

        if (_hookFaulted && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastHookRetryMono), monoNow) >= HookRecoveryRetryInterval)
        {
            Volatile.Write(ref _lastHookRetryMono, monoNow);
            if (_foregroundMonitor.TryStart(out _))
            {
                _hookFaulted = false;
                _foregroundStarted = true;
                MindTrackLogger.Info("Tracking", "HookRecovery", "Win32 foreground hook recovered.");
            }
        }

        var reconcileInterval = _foregroundMonitor.IsHookActive ? HealthyReconcileInterval : FallbackTickInterval;
        ForegroundAppInfo? reconciledApp = null;
        var hasReconciledApp = false;
        if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReconcileMono), monoNow) >= reconcileInterval)
        {
            Volatile.Write(ref _lastReconcileMono, monoNow);
            var current = _foregroundMonitor.GetCurrentForegroundApp();
            if (!ForegroundMatches(_latestForeground, current))
            {
                reconciledApp = current;
                hasReconciledApp = true;
                CurrentAppChanged?.Invoke(this, current);
            }
        }

        var flushDue = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastFlushMono), monoNow) >= FlushInterval;
        await EnqueueEvaluateCapturedAsync(
            wallNow,
            monoNow,
            hasReconciledApp,
            reconciledApp,
            flushImmediately: flushDue,
            bypassStoppingCheck: false).ConfigureAwait(false);
    }

    private void OnHookFaulted(object? sender, string reason)
    {
        _hookFaulted = true;
        Volatile.Write(ref _lastHookRetryMono, Stopwatch.GetTimestamp());
        MindTrackLogger.Warning("Tracking", "HookFaulted", $"Foreground hook fault reported ({reason}); entering fallback recovery mode.");
        _ = EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: false, appOverride: null, flushImmediately: false, bypassStoppingCheck: false);
    }

    private void OnForegroundChanged(object? sender, ForegroundAppInfo? app)
    {
        Volatile.Write(ref _lastReconcileMono, Stopwatch.GetTimestamp());
        CurrentAppChanged?.Invoke(this, app);
        _ = EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: app, flushImmediately: false, bypassStoppingCheck: false);
    }

    private void OnSessionLockChanged(object? sender, bool isLocked)
    {
        _isLocked = isLocked;
        _ = EnqueueEvaluateCapturedAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: false, appOverride: null, flushImmediately: isLocked, bypassStoppingCheck: false);
    }

    private void OnPowerStateChanged(object? sender, bool isSuspended)
    {
        _isSuspended = isSuspended;
        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        if (!isSuspended)
        {
            TimeZoneInfo.ClearCachedData();
            _accumulator.ResetMonotonicAnchor(now, ticks);
            var resumedApp = _foregroundMonitor.GetCurrentForegroundApp();
            _ = EnqueueEvaluateCapturedAsync(now, ticks, hasAppOverride: true, appOverride: resumedApp, flushImmediately: false, bypassStoppingCheck: false);
        }
        else
        {
            _ = EnqueueEvaluateCapturedAsync(now, ticks, hasAppOverride: false, appOverride: null, flushImmediately: true, bypassStoppingCheck: false);
        }
    }

    private Task EnqueueEvaluateCapturedAsync(
        DateTimeOffset wallNowUtc,
        long monotonicTicks,
        bool hasAppOverride,
        ForegroundAppInfo? appOverride,
        bool flushImmediately,
        bool bypassStoppingCheck)
    {
        lock (_evalChainSync)
        {
            if (_disposed || (_stopping && !bypassStoppingCheck))
                return Task.CompletedTask;

            _evalChain = _evalChain.ContinueWith(
                _ => SafeEvaluateAndFlushAsync(wallNowUtc, monotonicTicks, hasAppOverride, appOverride, flushImmediately),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
            return _evalChain;
        }
    }

    private async Task SafeEvaluateAndFlushAsync(
        DateTimeOffset wallNowUtc,
        long monotonicTicks,
        bool hasAppOverride,
        ForegroundAppInfo? appOverride,
        bool flushImmediately)
    {
        if (_disposed || _stopping)
            return;

        try
        {
            if (hasAppOverride)
                _latestForeground = appOverride;

            var evalCt = _evalCancelCts?.Token ?? CancellationToken.None;
            var requiresAdjustmentFlush = await EvaluateStateAsync(wallNowUtc, monotonicTicks, evalCt).ConfigureAwait(false);
            if ((flushImmediately || requiresAdjustmentFlush) && !_stopping && !_disposed)
            {
                await FlushPendingAsync(evalCt).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Tracking", "EventEvaluate", "Failed evaluating tracking state from OS event.", ex);
            UpdateReportedState(TrackingState.Recovering);
        }
    }

    private async Task<bool> EvaluateStateAsync(DateTimeOffset nowUtc, long monotonicTicks, CancellationToken ct)
    {
        if (_disposed)
            return false;

        TrackingState targetState;
        var shouldFlushAfterTransition = false;

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AppRecord? appRecord = null;
            var settingsSnapshot = _settings;
            var prevAccumulatorState = _accumulator.State;
            var idleThreshold = TimeSpan.FromSeconds(Math.Max(15, settingsSnapshot.IdleThresholdSeconds));
            IdleEvaluation? idleEval = null;

            if (_isSuspended)
            {
                targetState = TrackingState.Suspended;
            }
            else if (_isLocked)
            {
                targetState = TrackingState.Locked;
            }
            else if (_isPaused)
            {
                targetState = TrackingState.Paused;
            }
            else if (_isOnBreak)
            {
                if (_breakEndsAtUtc is DateTimeOffset breakEnd && nowUtc >= breakEnd)
                {
                    _isOnBreak = false;
                    _breakEndsAtUtc = null;
                    _latestForeground ??= _foregroundMonitor.GetCurrentForegroundApp();
                    var fgAfterBreak = _latestForeground;
                    if (fgAfterBreak is not null)
                    {
                        appRecord = await EnsureAppRecordAsync(fgAfterBreak, ct).ConfigureAwait(false);
                        if (appRecord.IsExcluded)
                            appRecord = null;
                    }
                    var eval = _idleDetector.EvaluateIdle(idleThreshold, settingsSnapshot.KeepActiveDuringMedia, fgAfterBreak?.ProcessId ?? 0, fgAfterBreak?.ExecutableName);
                    idleEval = eval;
                    targetState = eval.MeasurementUnavailable
                        ? TrackingState.Unknown
                        : (eval.IsIdle ? TrackingState.Idle : TrackingState.Active);
                }
                else
                {
                    targetState = TrackingState.Paused;
                }
            }
            else
            {
                var fg = _latestForeground;
                if (fg is not null)
                {
                    appRecord = await EnsureAppRecordAsync(fg, ct).ConfigureAwait(false);
                    if (appRecord.IsExcluded)
                    {
                        appRecord = null;
                    }
                }

                var eval = _idleDetector.EvaluateIdle(idleThreshold, settingsSnapshot.KeepActiveDuringMedia, fg?.ProcessId ?? 0, fg?.ExecutableName);
                idleEval = eval;
                targetState = eval.MeasurementUnavailable
                    ? TrackingState.Unknown
                    : (eval.IsIdle ? TrackingState.Idle : TrackingState.Active);
            }

            _accumulator.AdvanceMonotonic(nowUtc, monotonicTicks, targetState, appRecord);

            if (idleEval is IdleEvaluation ev)
            {
                if (prevAccumulatorState == TrackingState.Active &&
                    targetState == TrackingState.Idle &&
                    !ev.MeasurementUnavailable &&
                    !ev.KeptActiveByMediaOrController &&
                    !_hadMediaOrControllerKeepAlive)
                {
                    var backdate = ev.TimeSinceLastInput < idleThreshold
                        ? ev.TimeSinceLastInput
                        : idleThreshold;
                    if (backdate > TimeSpan.Zero)
                    {
                        var moved = _accumulator.ReclassifyRecentActiveToIdle(backdate);
                        if (moved > TimeSpan.Zero)
                            shouldFlushAfterTransition = true;
                    }
                }

                if (ev.KeptActiveByMediaOrController)
                {
                    _hadMediaOrControllerKeepAlive = true;
                }
                else if (!ev.IsIdle)
                {
                    _hadMediaOrControllerKeepAlive = false;
                }
                else if (targetState == TrackingState.Idle)
                {
                    _hadMediaOrControllerKeepAlive = false;
                }
            }
            else
            {
                _hadMediaOrControllerKeepAlive = false;
            }
        }
        finally
        {
            _stateLock.Release();
        }

        if (!_foregroundMonitor.IsHookActive)
        {
            _hookFaulted = true;
        }

        var effectiveUiState = _consecutiveFlushFailures >= 3
            ? TrackingState.Error
            : targetState == TrackingState.Unknown
                ? TrackingState.Unknown
                : (_consecutiveFlushFailures > 0 || (_hookFaulted && targetState is TrackingState.Active or TrackingState.Idle))
                    ? TrackingState.Recovering
                    : targetState;

        UpdateReportedState(effectiveUiState);
        return shouldFlushAfterTransition;
    }

    private void UpdateReportedState(TrackingState newState)
    {
        if (newState != _reportedState)
        {
            _reportedState = newState;
            TrackingStateChanged?.Invoke(this, newState);
        }
    }

    private async Task<AppRecord> EnsureAppRecordAsync(ForegroundAppInfo info, CancellationToken ct)
    {
        if (_appCache.TryGetValue(info.ExecutableName, out var cached))
            return cached;

        var defaultCategory = AppCategorizer.GetDefaultCategory(info.ExecutableName);
        var record = await _usageRepository.UpsertApplicationAsync(
            info.ExecutableName,
            info.DisplayName,
            info.ExecutablePath,
            defaultCategory,
            info.ObservedUtc,
            ct).ConfigureAwait(false);

        _appCache[record.ExecutableName] = record;
        return record;
    }

    private static bool ForegroundMatches(ForegroundAppInfo? a, ForegroundAppInfo? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return a.ProcessId == b.ProcessId &&
               string.Equals(a.ExecutableName, b.ExecutableName, StringComparison.OrdinalIgnoreCase);
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_stopSync)
        {
            if (_disposeTask is not null)
                return new ValueTask(_disposeTask);

            disposeTask = DisposeCoreAsync();
            _disposeTask = disposeTask;
        }
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        if (_disposed)
            return;

        await StopWithResultAsync().ConfigureAwait(false);
        _disposed = true;
        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
        {
            disposableSettings.Dispose();
        }

        // Only dispose synchronization primitives when no timed-out background tasks remain in flight.
        if (!_backgroundWorkUnsafeToDispose)
        {
            _flushLock.Dispose();
            _stateLock.Dispose();
            _lifecycleLock.Dispose();
        }
    }
}
