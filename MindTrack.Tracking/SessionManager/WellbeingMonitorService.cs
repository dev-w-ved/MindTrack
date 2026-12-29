using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.SessionManager;

public sealed class WellbeingMonitorService : IWellbeingMonitor
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);

    private readonly IUsageTracker _usageTracker;
    private readonly IWebsiteRepository _websiteRepository;
    private readonly ILimitsRepository _limitsRepository;
    private readonly IBreaksRepository _breaksRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ISettingsService _settingsService;
    private readonly bool _ownsSettingsService;
    private readonly INotificationService _notificationService;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly bool _usesCustomClock;

    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly ConcurrentDictionary<long, int> _breakActiveSeconds = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _snoozedUntilUtc = new();

    private volatile IReadOnlyList<UsageLimitRule> _limitRules = [];
    private volatile IReadOnlyList<BreakRule> _breakRules = [];
    private string _lastCheckedLocalDate = string.Empty;
    private string _bedtimeNotifiedNightKey = string.Empty;
    private DateTimeOffset? _awayStartedUtc;
    private long? _awayStartedMono;
    private DateTimeOffset _lastTickUtc;
    private long _lastTickMono;
    private double _tickSecondRemainder;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _started;
    private volatile bool _pausedForMaintenance;
    private bool _disposed;

    public WellbeingMonitorService(
        IUsageTracker usageTracker,
        IWebsiteRepository websiteRepository,
        ILimitsRepository limitsRepository,
        IBreaksRepository breaksRepository,
        ISettingsRepository settingsRepository,
        INotificationService notificationService,
        ISettingsService? settingsService = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _usageTracker = usageTracker;
        _websiteRepository = websiteRepository;
        _limitsRepository = limitsRepository;
        _breaksRepository = breaksRepository;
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
        _notificationService = notificationService;
        _usesCustomClock = utcNowProvider is not null;
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _lastTickUtc = _utcNowProvider();
        _lastTickMono = Stopwatch.GetTimestamp();
    }

    public event EventHandler<ActiveBreakPrompt>? BreakDue;
    public event EventHandler<UsageLimitStatus>? LimitAlertTriggered;
    internal bool HasActiveWorker => _started && _loopTask is { IsCompleted: false };

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started || _loopTask is not null)
                return;

            await ReloadRulesAsync(ct).ConfigureAwait(false);
            _lastTickUtc = _utcNowProvider();
            _lastTickMono = Stopwatch.GetTimestamp();
            _tickSecondRemainder = 0.0;
            _cts = new CancellationTokenSource();
            var loopToken = _cts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(loopToken));
            _started = true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopWorkerUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopWorkerUnsafeAsync(CancellationToken ct)
    {
        if (!_started && _cts is null && _loopTask is null)
            return;

        _started = false;
        var cts = _cts;
        var loopTask = _loopTask;
        _cts = null;
        _loopTask = null;

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Expected worker cancellation.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MindTrackLogger.Warning("Wellbeing", "ShutdownWorker", "Wellbeing monitor worker ended with unexpected exception.", ex);
            }
        }

        cts?.Dispose();
    }

    public async Task PauseForMaintenanceAsync(CancellationToken ct = default)
    {
        _pausedForMaintenance = true;
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        _tickGate.Release();
    }

    public Task ResumeFromMaintenanceAsync(CancellationToken ct = default)
    {
        _lastTickUtc = _utcNowProvider();
        _lastTickMono = Stopwatch.GetTimestamp();
        _tickSecondRemainder = 0.0;
        _pausedForMaintenance = false;
        return Task.CompletedTask;
    }

    public async Task ReloadRulesAsync(CancellationToken ct = default)
    {
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var today = DateOnly.FromDateTime(_utcNowProvider().ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await _limitsRepository.ResetDailyStatesIfNeededAsync(today, ct).ConfigureAwait(false);

            var limits = await _limitsRepository.GetAllLimitsAsync(ct).ConfigureAwait(false);
            var breaks = await _breaksRepository.GetAllBreakRulesAsync(ct).ConfigureAwait(false);

            await _sync.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _lastCheckedLocalDate = today;
                _limitRules = limits.ToArray();
                _breakRules = breaks.ToArray();

                var validRuleIds = _breakRules.Select(r => r.Id).ToHashSet();
                foreach (var key in _breakActiveSeconds.Keys.Where(k => !validRuleIds.Contains(k)).ToList())
                    _breakActiveSeconds.TryRemove(key, out _);

                foreach (var rule in _breakRules)
                    _breakActiveSeconds.TryAdd(rule.Id, 0);
            }
            finally
            {
                _sync.Release();
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public async Task<IReadOnlyList<UsageLimitStatus>> GetCurrentLimitStatusesAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(_utcNowProvider().ToLocalTime().DateTime);
        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (_limitRules.Any(r => !string.Equals(r.LastResetLocalDate, todayStr, StringComparison.Ordinal)))
        {
            await _limitsRepository.ResetDailyStatesIfNeededAsync(todayStr, ct).ConfigureAwait(false);
        }

        var activeByApp = await _usageTracker.GetTodayActiveSecondsByAppAsync(today, ct).ConfigureAwait(false);
        var activeByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);

        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var results = new List<UsageLimitStatus>(_limitRules.Count);
            foreach (var rule in _limitRules)
            {
                if (!string.Equals(rule.LastResetLocalDate, todayStr, StringComparison.Ordinal))
                {
                    rule.ExtraMinutesToday = 0;
                    rule.WarningStateToday = LimitWarningState.None;
                    rule.LastResetLocalDate = todayStr;
                }

                var lookupKey = ResolveLookupKey(rule);
                var used = rule.TargetType == LimitTargetType.Application
                    ? activeByApp.GetValueOrDefault(lookupKey, 0)
                    : SumMatchingDomainSeconds(activeByDomain, lookupKey);
                var effectiveSec = rule.EffectiveLimitMinutes * 60.0;
                var ratio = effectiveSec > 0 ? used / effectiveSec : 0.0;
                var state = ComputeWarningState(ratio);
                results.Add(new UsageLimitStatus(rule, used, ratio, state));
            }
            return results;
        }
        finally
        {
            _sync.Release();
        }
    }

    public IReadOnlyDictionary<long, int> GetBreakSecondsRemainingSnapshot()
    {
        var dict = new Dictionary<long, int>();
        foreach (var rule in _breakRules.ToList())
        {
            var target = Math.Max(60, rule.IntervalMinutes * 60);
            var elapsed = _breakActiveSeconds.GetValueOrDefault(rule.Id, 0);
            dict[rule.Id] = Math.Max(0, target - elapsed);
        }
        return dict;
    }

    public async Task SnoozeBreakAsync(long ruleId, int snoozeMinutes = 5, CancellationToken ct = default)
    {
        BreakRule? rule;
        DateTimeOffset nowUtc;
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
            if (rule is null)
                return;

            nowUtc = _utcNowProvider();
            _snoozedUntilUtc[ruleId] = nowUtc.AddMinutes(Math.Max(1, snoozeMinutes));
            _breakActiveSeconds[ruleId] = Math.Max(0, (rule.IntervalMinutes * 60) - 10);
        }
        finally
        {
            _tickGate.Release();
        }

        await _breaksRepository.RecordBreakActionAsync(new BreakHistoryRecord
        {
            RuleId = rule.Id,
            BreakKind = rule.Kind,
            Title = rule.Title,
            LocalDate = DateOnly.FromDateTime(nowUtc.ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TriggeredUtc = nowUtc,
            ActionTaken = BreakActionTaken.Snoozed,
            DurationSeconds = 0
        }, ct).ConfigureAwait(false);
    }

    public async Task CompleteBreakAsync(long ruleId, CancellationToken ct = default)
    {
        BreakRule? rule;
        DateTimeOffset nowUtc;
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
            if (rule is null)
                return;

            _breakActiveSeconds[ruleId] = 0;
            _snoozedUntilUtc.TryRemove(ruleId, out _);
            nowUtc = _utcNowProvider();
        }
        finally
        {
            _tickGate.Release();
        }

        await _breaksRepository.RecordBreakActionAsync(new BreakHistoryRecord
        {
            RuleId = rule.Id,
            BreakKind = rule.Kind,
            Title = rule.Title,
            LocalDate = DateOnly.FromDateTime(nowUtc.ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TriggeredUtc = nowUtc,
            ActionTaken = BreakActionTaken.Completed,
            DurationSeconds = rule.BreakDurationSeconds
        }, ct).ConfigureAwait(false);
    }

    public async Task DismissBreakAsync(long ruleId, CancellationToken ct = default)
    {
        BreakRule? rule;
        DateTimeOffset nowUtc;
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
            if (rule is null)
                return;

            _breakActiveSeconds[ruleId] = 0;
            _snoozedUntilUtc.TryRemove(ruleId, out _);
            nowUtc = _utcNowProvider();
        }
        finally
        {
            _tickGate.Release();
        }

        await _breaksRepository.RecordBreakActionAsync(new BreakHistoryRecord
        {
            RuleId = rule.Id,
            BreakKind = rule.Kind,
            Title = rule.Title,
            LocalDate = DateOnly.FromDateTime(nowUtc.ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TriggeredUtc = nowUtc,
            ActionTaken = BreakActionTaken.Dismissed,
            DurationSeconds = 0
        }, ct).ConfigureAwait(false);
    }

    public async Task TriggerManualBreakAsync(long ruleId, CancellationToken ct = default)
    {
        BreakRule? rule;
        DateTimeOffset nowUtc;
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
            if (rule is null)
                return;

            _breakActiveSeconds[ruleId] = 0;
            _snoozedUntilUtc.TryRemove(ruleId, out _);
            nowUtc = _utcNowProvider();
        }
        finally
        {
            _tickGate.Release();
        }

        BreakDue?.Invoke(this, new ActiveBreakPrompt(rule, nowUtc));
    }

    public async Task GrantExtraTimeAsync(long limitId, int extraMinutes = 15, CancellationToken ct = default)
    {
        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var today = DateOnly.FromDateTime(_utcNowProvider().ToLocalTime().DateTime);
            var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var activeByApp = await _usageTracker.GetTodayActiveSecondsByAppAsync(today, ct).ConfigureAwait(false);
            var activeByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);

            await _sync.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var rule = _limitRules.FirstOrDefault(l => l.Id == limitId);
                if (rule is null)
                    return;

                var baselineExtra = string.Equals(rule.LastResetLocalDate, todayStr, StringComparison.Ordinal)
                    ? rule.ExtraMinutesToday
                    : 0;
                var nextExtra = baselineExtra + Math.Max(1, extraMinutes);
                var effectiveLimitMin = Math.Max(1, rule.DailyLimitMinutes + nextExtra);
                var lookupKey = ResolveLookupKey(rule);
                var used = rule.TargetType == LimitTargetType.Application
                    ? activeByApp.GetValueOrDefault(lookupKey, 0)
                    : SumMatchingDomainSeconds(activeByDomain, lookupKey);
                var ratio = used / (effectiveLimitMin * 60.0);
                var nextState = ComputeWarningState(ratio);

                await _limitsRepository.UpdateLimitStateAsync(
                    rule.Id,
                    todayStr,
                    nextExtra,
                    nextState,
                    ct).ConfigureAwait(false);

                rule.ExtraMinutesToday = nextExtra;
                rule.LastResetLocalDate = todayStr;
                rule.WarningStateToday = nextState;
            }
            finally
            {
                _sync.Release();
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await EvaluateTickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    MindTrackLogger.Error("Wellbeing", "MonitorLoop", "Transient failure in break/limit monitoring tick; continuing.", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    internal async Task EvaluateTickAsync(CancellationToken ct = default)
    {
        if (_pausedForMaintenance || _disposed)
            return;

        await _tickGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pausedForMaintenance || _disposed)
                return;

            var nowUtc = _utcNowProvider();
            var nowMono = Stopwatch.GetTimestamp();
            var rawGapSec = _usesCustomClock
                ? (nowUtc - _lastTickUtc).TotalSeconds
                : Stopwatch.GetElapsedTime(_lastTickMono, nowMono).TotalSeconds;
            _lastTickUtc = nowUtc;
            _lastTickMono = nowMono;

            var clampedInterval = Math.Clamp(rawGapSec, 0.0, 15.0);
            _tickSecondRemainder += clampedInterval;
            var deltaSec = (int)Math.Floor(_tickSecondRemainder);
            _tickSecondRemainder -= deltaSec;

            var settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
            var localNowOffset = nowUtc.ToLocalTime();
            var today = DateOnly.FromDateTime(localNowOffset.DateTime);
            var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!string.Equals(_lastCheckedLocalDate, todayStr, StringComparison.Ordinal))
            {
                await ReloadRulesAsync(ct).ConfigureAwait(false);
            }

            // Treat transient hook recovery (`TrackingState.Recovering`) as non-away so brief re-attach doesn't reset break progress.
            var resetRuleIdsOnReturn = new HashSet<long>();
            var currentState = _usageTracker.CurrentState;
            var isAway = currentState is not (TrackingState.Active or TrackingState.Recovering);
            if (isAway)
            {
                _awayStartedUtc ??= nowUtc;
                _awayStartedMono ??= nowMono;
            }
            else if (currentState == TrackingState.Active)
            {
                if (_awayStartedUtc is DateTimeOffset awayStart)
                {
                    var awaySeconds = _usesCustomClock || _awayStartedMono is null
                        ? (nowUtc - awayStart).TotalSeconds
                        : Stopwatch.GetElapsedTime(_awayStartedMono.Value, nowMono).TotalSeconds;
                    _awayStartedUtc = null;
                    _awayStartedMono = null;
                    foreach (var rule in _breakRules)
                    {
                        if (awaySeconds >= Math.Max(20, rule.BreakDurationSeconds))
                        {
                            _breakActiveSeconds[rule.Id] = 0;
                            _snoozedUntilUtc.TryRemove(rule.Id, out _);
                            resetRuleIdsOnReturn.Add(rule.Id);
                        }
                    }
                }
                else if (rawGapSec >= 60)
                {
                    foreach (var rule in _breakRules)
                    {
                        if (rawGapSec >= Math.Max(20, rule.BreakDurationSeconds))
                        {
                            _breakActiveSeconds[rule.Id] = 0;
                            _snoozedUntilUtc.TryRemove(rule.Id, out _);
                            resetRuleIdsOnReturn.Add(rule.Id);
                        }
                    }
                }
            }

            // 0. Gentle Bedtime Routine Reminder (fires across midnight when active; never shuts down computer)
            if (settings.BedtimeRemindersEnabled &&
                currentState == TrackingState.Active)
            {
                var nowLocal = TimeOnly.FromDateTime(localNowOffset.DateTime);
                var bedtime = new TimeOnly(Math.Clamp(settings.BedtimeHour, 0, 23), Math.Clamp(settings.BedtimeMinute, 0, 59));
                var wakeUp = new TimeOnly(Math.Clamp(settings.WakeUpHour, 0, 23), Math.Clamp(settings.WakeUpMinute, 0, 59));
                var isLateNight = bedtime > wakeUp ? (nowLocal >= bedtime || nowLocal < wakeUp) : (nowLocal >= bedtime && nowLocal < wakeUp);
                var sleepNightDate = bedtime > wakeUp && nowLocal < wakeUp ? today.AddDays(-1) : today;
                var sleepNightKey = sleepNightDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (isLateNight && !string.Equals(_bedtimeNotifiedNightKey, sleepNightKey, StringComparison.Ordinal))
                {
                    _bedtimeNotifiedNightKey = sleepNightKey;
                    _notificationService.ShowNotification(
                        "Bedtime Routine Reminder",
                        $"It is past your {bedtime:HH:mm} bedtime. Consider winding down for better rest.");
                }
            }

            // 1. Evaluate Break Reminders (only count active screen time, and only surface alerts when enabled)
            if (currentState == TrackingState.Active && deltaSec > 0)
            {
                var duePrompts = new List<ActiveBreakPrompt>();
                foreach (var rule in _breakRules.ToList())
                {
                    if (!rule.IsEnabled || resetRuleIdsOnReturn.Contains(rule.Id))
                        continue;

                    if (_snoozedUntilUtc.TryGetValue(rule.Id, out var snoozeEnd) && nowUtc < snoozeEnd)
                        continue;

                    var accumulated = _breakActiveSeconds.AddOrUpdate(rule.Id, deltaSec, (_, cur) => cur + deltaSec);
                    var thresholdSec = Math.Max(60, rule.IntervalMinutes * 60);
                    if (accumulated >= thresholdSec)
                    {
                        _breakActiveSeconds[rule.Id] = 0;
                        _snoozedUntilUtc.TryRemove(rule.Id, out _);
                        duePrompts.Add(new ActiveBreakPrompt(rule, nowUtc));
                    }
                }

                if (settings.ShowBreakReminders)
                {
                    foreach (var prompt in duePrompts)
                    {
                        _notificationService.ShowNotification(prompt.Rule.Title, prompt.Rule.Message);
                        BreakDue?.Invoke(this, prompt);
                    }
                }
            }

            // 2. Evaluate Application & Website Usage Limits (skip DB queries when no enabled rules exist)
            var currentRules = _limitRules;
            if (!currentRules.Any(r => r.IsEnabled))
                return;

            var activeByApp = currentRules.Any(r => r.IsEnabled && r.TargetType == LimitTargetType.Application)
                ? await _usageTracker.GetTodayActiveSecondsByAppAsync(today, ct).ConfigureAwait(false)
                : (IReadOnlyDictionary<string, long>)new Dictionary<string, long>();
            var activeByDomain = currentRules.Any(r => r.IsEnabled && r.TargetType == LimitTargetType.Website)
                ? await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false)
                : (IReadOnlyDictionary<string, long>)new Dictionary<string, long>();
            var triggeredAlerts = new List<(UsageLimitStatus Status, string Title, string Body, bool IsWarning)>();

            await _sync.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var rule in _limitRules)
                {
                    if (!rule.IsEnabled)
                        continue;

                    var lookupKey = ResolveLookupKey(rule);
                    var usedSec = rule.TargetType == LimitTargetType.Application
                        ? activeByApp.GetValueOrDefault(lookupKey, 0)
                        : SumMatchingDomainSeconds(activeByDomain, lookupKey);
                    var effectiveLimitSec = rule.EffectiveLimitMinutes * 60.0;
                    var ratio = effectiveLimitSec > 0 ? usedSec / effectiveLimitSec : 0.0;
                    var newState = ComputeWarningState(ratio);

                    if (newState > rule.WarningStateToday)
                    {
                        await _limitsRepository.UpdateLimitStateAsync(
                            rule.Id,
                            todayStr,
                            rule.ExtraMinutesToday,
                            newState,
                            ct).ConfigureAwait(false);

                        rule.WarningStateToday = newState;
                        rule.LastResetLocalDate = todayStr;

                        var status = new UsageLimitStatus(rule, usedSec, ratio, newState);
                        var (title, msg, warn) = BuildLimitAlertMessage(status);
                        triggeredAlerts.Add((status, title, msg, warn));
                    }
                }
            }
            finally
            {
                _sync.Release();
            }

            foreach (var alert in triggeredAlerts)
            {
                if (settings.ShowLimitAlerts)
                {
                    _notificationService.ShowNotification(alert.Title, alert.Body, alert.IsWarning);
                }
                LimitAlertTriggered?.Invoke(this, alert.Status);
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private static string ResolveLookupKey(UsageLimitRule rule) =>
        rule.TargetType == LimitTargetType.Website
            ? (WebsiteCategorizer.NormalizeDomain(rule.TargetKey) is { Length: > 0 } norm ? norm : rule.TargetKey)
            : rule.TargetKey;

    private static long SumMatchingDomainSeconds(IReadOnlyDictionary<string, long> activeByDomain, string ruleDomain)
    {
        if (string.IsNullOrWhiteSpace(ruleDomain))
            return 0;

        long total = 0;
        var suffix = "." + ruleDomain;
        foreach (var kv in activeByDomain)
        {
            if (string.Equals(kv.Key, ruleDomain, StringComparison.OrdinalIgnoreCase) ||
                kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                total += kv.Value;
            }
        }
        return total;
    }

    private static LimitWarningState ComputeWarningState(double ratio)
    {
        if (ratio >= 1.0) return LimitWarningState.Reached100;
        if (ratio >= 0.90) return LimitWarningState.Warn90;
        if (ratio >= 0.75) return LimitWarningState.Warn75;
        return LimitWarningState.None;
    }

    private static (string Title, string Body, bool IsWarning) BuildLimitAlertMessage(UsageLimitStatus status)
    {
        var usedText = DurationFormatter.FormatCompact(status.UsedSecondsToday);
        var limitText = DurationFormatter.FormatCompact(status.Rule.EffectiveLimitMinutes * 60L);
        return status.WarningState switch
        {
            LimitWarningState.Reached100 => (
                $"Daily Limit Reached: {status.Rule.DisplayName}",
                $"You reached your {limitText} daily budget ({usedText} used). Open Limits to grant extra time.",
                true),
            LimitWarningState.Warn90 => (
                $"90% Limit Alert: {status.Rule.DisplayName}",
                $"{usedText} of {limitText} used today.",
                true),
            _ => (
                $"75% Limit Notice: {status.Rule.DisplayName}",
                $"{usedText} of {limitText} used today.",
                false)
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed))
            return;

        try
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed)
                return;

            _disposed = true;
            await StopWorkerUnsafeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
            disposableSettings.Dispose();
        _sync.Dispose();
        _lifecycleLock.Dispose();
        _tickGate.Dispose();
    }
}
