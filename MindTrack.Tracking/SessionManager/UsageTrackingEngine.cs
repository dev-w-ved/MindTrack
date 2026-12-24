using System.Collections.Concurrent;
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

    private readonly IForegroundMonitor _foregroundMonitor;
    private readonly IIdleDetector _idleDetector;
    private readonly ISystemEventMonitor _systemEventMonitor;
    private readonly IUsageRepository _usageRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IWebsiteRepository? _websiteRepository;
    private readonly ISettingsService _settingsService;
    private readonly bool _ownsSettingsService;
    private readonly IInsightsService _insightsService;
    private readonly SessionTimeAccumulator _accumulator = new();
    private readonly ConcurrentDictionary<string, AppRecord> _appCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _evalChainSync = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task _evalChain = Task.CompletedTask;
    private UserSettings _settings = new();
    private ForegroundAppInfo? _latestForeground;
    private long _lastFlushMono = Stopwatch.GetTimestamp();
    private long _lastReconcileMono = Stopwatch.GetTimestamp();
    private long _lastHookRetryMono = Stopwatch.GetTimestamp();
    private TrackingState _reportedState = TrackingState.Stopped;
    private int _consecutiveFlushFailures;
    private bool _hadMediaOrControllerKeepAlive;
    private volatile bool _hookFaulted;
    private volatile bool _isLocked;
    private volatile bool _isSuspended;
    private volatile bool _isPaused;
    private volatile bool _isOnBreak;
    private DateTimeOffset? _breakEndsAtUtc;
    private volatile bool _stopping;
    private bool _started;
    private bool _resourcesAttached;
    private bool _foregroundStarted;
    private bool _systemMonitorStartedSeparately;
    private bool _disposed;

    public UsageTrackingEngine(
        IForegroundMonitor foregroundMonitor,
        IIdleDetector idleDetector,
        ISystemEventMonitor systemEventMonitor,
        IUsageRepository usageRepository,
        ISettingsRepository settingsRepository,
        IInsightsService insightsService,
        ISettingsService? settingsService = null,
        IWebsiteRepository? websiteRepository = null)
    {
        _foregroundMonitor = foregroundMonitor;
        _idleDetector = idleDetector;
        _systemEventMonitor = systemEventMonitor;
        _usageRepository = usageRepository;
        _settingsRepository = settingsRepository;
        _insightsService = insightsService;
        _websiteRepository = websiteRepository;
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
            var sameMonitorInstance = ReferenceEquals(_foregroundMonitor, _systemEventMonitor);
            try
            {
                await _usageRepository.InitializeAsync(ct).ConfigureAwait(false);
                var settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
                _settings = settings;
                _isPaused = !settings.TrackingEnabled;
                _settingsService.SettingsChanged += OnSettingsChanged;
                _resourcesAttached = true;

                var existingApps = await _usageRepository.GetAllApplicationsAsync(ct).ConfigureAwait(false);
                foreach (var app in existingApps)
                {
                    _appCache[app.ExecutableName] = app;
                }

                _foregroundMonitor.ForegroundChanged += OnForegroundChanged;
                _foregroundMonitor.HookFaulted += OnHookFaulted;
                _systemEventMonitor.SessionLockChanged += OnSessionLockChanged;
                _systemEventMonitor.PowerStateChanged += OnPowerStateChanged;

                var startMono = Stopwatch.GetTimestamp();
                Volatile.Write(ref _lastFlushMono, startMono);
                Volatile.Write(ref _lastReconcileMono, startMono);

                _foregroundStarted = true;
                if (!_foregroundMonitor.TryStart(out var hookError))
                {
                    _hookFaulted = true;
                    Volatile.Write(ref _lastHookRetryMono, startMono);
                    MindTrackLogger.Warning("Tracking", "EngineStart", $"Primary foreground hook unavailable ({hookError}); using reconciliation fallback.");
                }
                else
                {
                    _hookFaulted = false;
                }

                // When Win32EventHost implements both interfaces, never call Start() a second time on the same instance.
                if (!sameMonitorInstance)
                {
                    try
                    {
                        _systemEventMonitor.Start();
                        _systemMonitorStartedSeparately = true;
                    }
                    catch (Exception ex)
                    {
                        MindTrackLogger.Warning("Tracking", "SystemEventStart", "System event monitor failed to start; lock/sleep notifications may be unavailable.", ex);
                    }
                }

                _latestForeground = _foregroundMonitor.GetCurrentForegroundApp();
                await EvaluateStateAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), ct).ConfigureAwait(false);

                _cts = new CancellationTokenSource();
                _loopTask = Task.Run(() => RunBackgroundLoopAsync(_cts.Token));
                _started = true;
            }
            catch
            {
                await RollbackPartialStartAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task RollbackPartialStartAsync()
    {
        _stopping = true;
        _started = false;
        DetachEventHandlers();

        if (_cts is not null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { /* ignore */ }
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                _loopTask = null;
            }
            _cts.Dispose();
            _cts = null;
        }

        if (_foregroundStarted)
        {
            try { _foregroundMonitor.Stop(); }
            catch (Exception ex) { MindTrackLogger.Warning("Tracking", "RollbackStop", "Error stopping foreground monitor during rollback.", ex); }
            _foregroundStarted = false;
        }

        if (_systemMonitorStartedSeparately)
        {
            try { _systemEventMonitor.Stop(); }
            catch (Exception ex) { MindTrackLogger.Warning("Tracking", "RollbackStop", "Error stopping system monitor during rollback.", ex); }
            _systemMonitorStartedSeparately = false;
        }

        _resourcesAttached = false;
        UpdateReportedState(TrackingState.Stopped);
    }

    private void DetachEventHandlers()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _foregroundMonitor.ForegroundChanged -= OnForegroundChanged;
        _foregroundMonitor.HookFaulted -= OnHookFaulted;
        _systemEventMonitor.SessionLockChanged -= OnSessionLockChanged;
        _systemEventMonitor.PowerStateChanged -= OnPowerStateChanged;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_started && !_resourcesAttached && _loopTask is null && _cts is null && !_foregroundStarted && !_systemMonitorStartedSeparately)
                return;

            _stopping = true;
            _started = false;
            _resourcesAttached = false;
            DetachEventHandlers();

            if (_cts is not null)
            {
                await _cts.CancelAsync().ConfigureAwait(false);
                if (_loopTask is not null)
                {
                    try { await _loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    _loopTask = null;
                }
                _cts.Dispose();
                _cts = null;
            }

            Task pendingEval;
            lock (_evalChainSync)
            {
                pendingEval = _evalChain;
            }
            try { await pendingEval.ConfigureAwait(false); } catch (Exception ex) { MindTrackLogger.Warning("Tracking", "ShutdownEval", "Pending evaluation task faulted during shutdown.", ex); }

            if (_foregroundStarted || !ReferenceEquals(_foregroundMonitor, _systemEventMonitor))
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

            await _stateLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _accumulator.ForceCloseCurrent(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), SessionEndReason.Shutdown);
            }
            finally
            {
                _stateLock.Release();
            }

            await FlushPendingAsync(ct).ConfigureAwait(false);
            UpdateReportedState(TrackingState.Stopped);
        }
        finally
        {
            _lifecycleLock.Release();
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
        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var items = _accumulator.SnapshotForFlush();
            if (items.Count == 0)
                return;

            try
            {
                var sessions = items.Select(i => i.Snapshot).ToList();
                await _usageRepository.PersistSessionsBatchAsync(sessions, ct).ConfigureAwait(false);
                _accumulator.MarkFlushed(items);
                Volatile.Write(ref _lastFlushMono, Stopwatch.GetTimestamp());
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
                UsageDataFlushed?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _consecutiveFlushFailures++;
                MindTrackLogger.Error("Tracking", "DatabaseFlush", $"Batch flush failed (attempt #{_consecutiveFlushFailures}).", ex);
                UpdateReportedState(_consecutiveFlushFailures >= 3 ? TrackingState.Error : TrackingState.Recovering);
            }
        }
        finally
        {
            _flushLock.Release();
        }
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

            var requiresAdjustmentFlush = await EvaluateStateAsync(wallNowUtc, monotonicTicks, CancellationToken.None).ConfigureAwait(false);
            if ((flushImmediately || requiresAdjustmentFlush) && !_stopping && !_disposed)
            {
                await FlushPendingAsync(CancellationToken.None).ConfigureAwait(false);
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
        {
            disposableSettings.Dispose();
        }
        _flushLock.Dispose();
        _stateLock.Dispose();
        _lifecycleLock.Dispose();
    }
}
