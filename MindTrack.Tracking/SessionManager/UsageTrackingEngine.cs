using System.Collections.Concurrent;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.SessionManager;

public sealed class UsageTrackingEngine : IUsageTracker
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);

    private readonly IForegroundMonitor _foregroundMonitor;
    private readonly IIdleDetector _idleDetector;
    private readonly ISystemEventMonitor _systemEventMonitor;
    private readonly IUsageRepository _usageRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IInsightsService _insightsService;
    private readonly SessionTimeAccumulator _accumulator = new();
    private readonly ConcurrentDictionary<string, AppRecord> _appCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private UserSettings _settings = new();
    private ForegroundAppInfo? _latestForeground;
    private DateTimeOffset _lastFlushUtc = DateTimeOffset.UtcNow;
    private bool _isLocked;
    private bool _isSuspended;
    private bool _isPaused;
    private bool _started;
    private bool _disposed;

    public UsageTrackingEngine(
        IForegroundMonitor foregroundMonitor,
        IIdleDetector idleDetector,
        ISystemEventMonitor systemEventMonitor,
        IUsageRepository usageRepository,
        ISettingsRepository settingsRepository,
        IInsightsService insightsService)
    {
        _foregroundMonitor = foregroundMonitor;
        _idleDetector = idleDetector;
        _systemEventMonitor = systemEventMonitor;
        _usageRepository = usageRepository;
        _settingsRepository = settingsRepository;
        _insightsService = insightsService;
    }

    public TrackingState CurrentState => _accumulator.State;
    public ForegroundAppInfo? CurrentApp => _latestForeground;
    public bool IsPaused => _isPaused;

    public event EventHandler<TrackingState>? TrackingStateChanged;
    public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged;
    public event EventHandler? UsageDataFlushed;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_started)
            return;

        await _usageRepository.InitializeAsync(ct).ConfigureAwait(false);
        _settings = await _settingsRepository.GetSettingsAsync(ct).ConfigureAwait(false);
        _isPaused = !_settings.TrackingEnabled;

        var existingApps = await _usageRepository.GetAllApplicationsAsync(ct).ConfigureAwait(false);
        foreach (var app in existingApps)
        {
            _appCache[app.ExecutableName] = app;
        }

        _foregroundMonitor.ForegroundChanged += OnForegroundChanged;
        _systemEventMonitor.SessionLockChanged += OnSessionLockChanged;
        _systemEventMonitor.PowerStateChanged += OnPowerStateChanged;

        _foregroundMonitor.Start();
        _systemEventMonitor.Start();

        _latestForeground = _foregroundMonitor.GetCurrentForegroundApp();
        await EvaluateStateAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunBackgroundLoopAsync(_cts.Token));
        _started = true;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (!_started)
            return;

        _started = false;
        _foregroundMonitor.ForegroundChanged -= OnForegroundChanged;
        _systemEventMonitor.SessionLockChanged -= OnSessionLockChanged;
        _systemEventMonitor.PowerStateChanged -= OnPowerStateChanged;

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            _cts.Dispose();
            _cts = null;
        }

        _foregroundMonitor.Stop();
        _systemEventMonitor.Stop();

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _accumulator.ForceCloseCurrent(DateTimeOffset.UtcNow, SessionEndReason.Shutdown);
        }
        finally
        {
            _stateLock.Release();
        }

        await FlushPendingAsync(ct).ConfigureAwait(false);
        TrackingStateChanged?.Invoke(this, TrackingState.Stopped);
    }

    public async Task PauseAsync(CancellationToken ct = default)
    {
        _isPaused = true;
        _settings.TrackingEnabled = false;
        await _settingsRepository.SaveSettingsAsync(_settings, ct).ConfigureAwait(false);
        await EvaluateStateAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        await FlushPendingAsync(ct).ConfigureAwait(false);
    }

    public async Task ResumeAsync(CancellationToken ct = default)
    {
        _isPaused = false;
        _settings.TrackingEnabled = true;
        await _settingsRepository.SaveSettingsAsync(_settings, ct).ConfigureAwait(false);
        _latestForeground = _foregroundMonitor.GetCurrentForegroundApp();
        await EvaluateStateAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    public void ReloadSettings(UserSettings settings)
    {
        _settings = settings;
        _isPaused = !settings.TrackingEnabled;
        _ = SafeEvaluateAndFlushAsync(flushImmediately: false);
    }

    public void InvalidateAppCache()
    {
        _appCache.Clear();
    }

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        var items = _accumulator.SnapshotForFlush();
        if (items.Count == 0)
            return;

        var sessions = items.Select(i => i.Snapshot).ToList();
        await _usageRepository.PersistSessionsBatchAsync(sessions, ct).ConfigureAwait(false);
        _accumulator.MarkFlushed(items);
        _lastFlushUtc = DateTimeOffset.UtcNow;
        UsageDataFlushed?.Invoke(this, EventArgs.Empty);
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

        // Merge live un-flushed seconds for accurate real-time UI without waiting for SQLite batch write.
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

            summary.TotalActiveSeconds += delta.ActiveSeconds;
            summary.TotalIdleSeconds += delta.IdleSeconds;
            if (delta.EndUtc > summary.LastUsedUtc)
                summary.LastUsedUtc = delta.EndUtc;

            if (delta.LocalHour is >= 0 and < 24)
            {
                hourlyActive[delta.LocalHour] += delta.ActiveSeconds;
                hourlyIdle[delta.LocalHour] += delta.IdleSeconds;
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
            map[delta.ExecutableName] = map.GetValueOrDefault(delta.ExecutableName) + delta.ActiveSeconds;
        }

        return map;
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var current = _foregroundMonitor.GetCurrentForegroundApp();
                if (!ForegroundMatches(_latestForeground, current))
                {
                    _latestForeground = current;
                    CurrentAppChanged?.Invoke(this, current);
                }

                await EvaluateStateAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);

                if (DateTimeOffset.UtcNow - _lastFlushUtc >= FlushInterval)
                {
                    await FlushPendingAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private void OnForegroundChanged(object? sender, ForegroundAppInfo? app)
    {
        _latestForeground = app;
        CurrentAppChanged?.Invoke(this, app);
        _ = SafeEvaluateAndFlushAsync(flushImmediately: false);
    }

    private void OnSessionLockChanged(object? sender, bool isLocked)
    {
        _isLocked = isLocked;
        _ = SafeEvaluateAndFlushAsync(flushImmediately: isLocked);
    }

    private void OnPowerStateChanged(object? sender, bool isSuspended)
    {
        _isSuspended = isSuspended;
        _ = SafeEvaluateAndFlushAsync(flushImmediately: isSuspended);
    }

    private async Task SafeEvaluateAndFlushAsync(bool flushImmediately)
    {
        try
        {
            await EvaluateStateAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
            if (flushImmediately)
            {
                await FlushPendingAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Keep background OS event hooks resilient against transient cancellation/IO issues.
        }
    }

    private async Task EvaluateStateAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        TrackingState previousState;
        TrackingState targetState;

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            previousState = _accumulator.State;
            AppRecord? appRecord = null;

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

                var idleThreshold = TimeSpan.FromSeconds(Math.Max(15, _settings.IdleThresholdSeconds));
                var isIdle = _idleDetector.IsIdle(idleThreshold);
                targetState = isIdle ? TrackingState.Idle : TrackingState.Active;
            }

            _accumulator.AdvanceTo(DateTimeOffset.UtcNow > nowUtc ? DateTimeOffset.UtcNow : nowUtc, targetState, appRecord);
        }
        finally
        {
            _stateLock.Release();
        }

        if (targetState != previousState)
        {
            TrackingStateChanged?.Invoke(this, targetState);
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

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _stateLock.Dispose();
    }
}
