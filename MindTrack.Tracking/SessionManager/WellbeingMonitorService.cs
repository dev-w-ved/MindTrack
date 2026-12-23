using System.Collections.Concurrent;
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
    private readonly INotificationService _notificationService;

    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly ConcurrentDictionary<long, int> _breakActiveSeconds = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _snoozedUntilUtc = new();

    private volatile IReadOnlyList<UsageLimitRule> _limitRules = [];
    private volatile IReadOnlyList<BreakRule> _breakRules = [];
    private string _lastCheckedLocalDate = string.Empty;
    private string _bedtimeNotifiedLocalDate = string.Empty;
    private DateTimeOffset _lastTickUtc = DateTimeOffset.UtcNow;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _started;
    private bool _disposed;

    public WellbeingMonitorService(
        IUsageTracker usageTracker,
        IWebsiteRepository websiteRepository,
        ILimitsRepository limitsRepository,
        IBreaksRepository breaksRepository,
        ISettingsRepository settingsRepository,
        INotificationService notificationService)
    {
        _usageTracker = usageTracker;
        _websiteRepository = websiteRepository;
        _limitsRepository = limitsRepository;
        _breaksRepository = breaksRepository;
        _settingsRepository = settingsRepository;
        _notificationService = notificationService;
    }

    public event EventHandler<ActiveBreakPrompt>? BreakDue;
    public event EventHandler<UsageLimitStatus>? LimitAlertTriggered;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_started)
            return;

        await ReloadRulesAsync(ct).ConfigureAwait(false);
        _lastTickUtc = DateTimeOffset.UtcNow;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        _started = true;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (!_started)
            return;

        _started = false;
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
    }

    public async Task ReloadRulesAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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

    public async Task<IReadOnlyList<UsageLimitStatus>> GetCurrentLimitStatusesAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var activeByApp = await _usageTracker.GetTodayActiveSecondsByAppAsync(today, ct).ConfigureAwait(false);
        var activeByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);

        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var results = new List<UsageLimitStatus>(_limitRules.Count);
            foreach (var rule in _limitRules)
            {
                if (rule.LastResetLocalDate != todayStr)
                {
                    rule.ExtraMinutesToday = 0;
                    rule.WarningStateToday = LimitWarningState.None;
                    rule.LastResetLocalDate = todayStr;
                }

                var used = rule.TargetType == LimitTargetType.Application
                    ? activeByApp.GetValueOrDefault(rule.TargetKey, 0)
                    : activeByDomain.GetValueOrDefault(rule.TargetKey, 0);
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
        var rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null)
            return;

        _snoozedUntilUtc[ruleId] = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, snoozeMinutes));
        _breakActiveSeconds[ruleId] = Math.Max(0, (rule.IntervalMinutes * 60) - 10);

        await _breaksRepository.RecordBreakActionAsync(new BreakHistoryRecord
        {
            RuleId = rule.Id,
            BreakKind = rule.Kind,
            Title = rule.Title,
            LocalDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TriggeredUtc = DateTimeOffset.UtcNow,
            ActionTaken = BreakActionTaken.Snoozed,
            DurationSeconds = 0
        }, ct).ConfigureAwait(false);
    }

    public async Task CompleteBreakAsync(long ruleId, CancellationToken ct = default)
    {
        var rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null)
            return;

        _breakActiveSeconds[ruleId] = 0;
        _snoozedUntilUtc.TryRemove(ruleId, out _);

        await _breaksRepository.RecordBreakActionAsync(new BreakHistoryRecord
        {
            RuleId = rule.Id,
            BreakKind = rule.Kind,
            Title = rule.Title,
            LocalDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TriggeredUtc = DateTimeOffset.UtcNow,
            ActionTaken = BreakActionTaken.Completed,
            DurationSeconds = rule.BreakDurationSeconds
        }, ct).ConfigureAwait(false);
    }

    public async Task DismissBreakAsync(long ruleId, CancellationToken ct = default)
    {
        var rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null)
            return;

        _breakActiveSeconds[ruleId] = 0;
        _snoozedUntilUtc.TryRemove(ruleId, out _);

        await _breaksRepository.RecordBreakActionAsync(new BreakHistoryRecord
        {
            RuleId = rule.Id,
            BreakKind = rule.Kind,
            Title = rule.Title,
            LocalDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TriggeredUtc = DateTimeOffset.UtcNow,
            ActionTaken = BreakActionTaken.Dismissed,
            DurationSeconds = 0
        }, ct).ConfigureAwait(false);
    }

    public Task TriggerManualBreakAsync(long ruleId, CancellationToken ct = default)
    {
        var rule = _breakRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is not null)
        {
            _breakActiveSeconds[ruleId] = 0;
            BreakDue?.Invoke(this, new ActiveBreakPrompt(rule, DateTimeOffset.UtcNow));
        }
        return Task.CompletedTask;
    }

    public async Task GrantExtraTimeAsync(long limitId, int extraMinutes = 15, CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var activeByApp = await _usageTracker.GetTodayActiveSecondsByAppAsync(today, ct).ConfigureAwait(false);
        var activeByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);

        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rule = _limitRules.FirstOrDefault(l => l.Id == limitId);
            if (rule is null)
                return;

            rule.ExtraMinutesToday += Math.Max(1, extraMinutes);
            rule.LastResetLocalDate = todayStr;

            var used = rule.TargetType == LimitTargetType.Application
                ? activeByApp.GetValueOrDefault(rule.TargetKey, 0)
                : activeByDomain.GetValueOrDefault(rule.TargetKey, 0);
            var ratio = used / (rule.EffectiveLimitMinutes * 60.0);
            rule.WarningStateToday = ComputeWarningState(ratio);

            await _limitsRepository.UpdateLimitStateAsync(
                rule.Id,
                todayStr,
                rule.ExtraMinutesToday,
                rule.WarningStateToday,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _sync.Release();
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
        var nowUtc = DateTimeOffset.UtcNow;
        var deltaSec = (int)Math.Clamp((nowUtc - _lastTickUtc).TotalSeconds, 0, 15);
        _lastTickUtc = nowUtc;

        var settings = await _settingsRepository.GetSettingsAsync(ct).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (!string.Equals(_lastCheckedLocalDate, todayStr, StringComparison.Ordinal))
        {
            await ReloadRulesAsync(ct).ConfigureAwait(false);
        }

        // 0. Gentle Bedtime Routine Reminder (never shuts down computer)
        if (settings.BedtimeRemindersEnabled &&
            _usageTracker.CurrentState == TrackingState.Active &&
            !string.Equals(_bedtimeNotifiedLocalDate, todayStr, StringComparison.Ordinal))
        {
            var nowLocal = TimeOnly.FromDateTime(DateTime.Now);
            var bedtime = new TimeOnly(Math.Clamp(settings.BedtimeHour, 0, 23), Math.Clamp(settings.BedtimeMinute, 0, 59));
            var wakeUp = new TimeOnly(Math.Clamp(settings.WakeUpHour, 0, 23), Math.Clamp(settings.WakeUpMinute, 0, 59));
            var isLateNight = bedtime > wakeUp ? (nowLocal >= bedtime || nowLocal < wakeUp) : (nowLocal >= bedtime && nowLocal < wakeUp);
            if (isLateNight && nowLocal >= bedtime)
            {
                _bedtimeNotifiedLocalDate = todayStr;
                _notificationService.ShowNotification(
                    "Bedtime Routine Reminder",
                    $"It is past your {bedtime:HH:mm} bedtime. Consider winding down for better rest.");
            }
        }

        // 1. Evaluate Break Reminders (only count active screen time)
        if (_usageTracker.CurrentState == TrackingState.Active && deltaSec > 0)
        {
            var duePrompts = new List<ActiveBreakPrompt>();
            foreach (var rule in _breakRules.ToList())
            {
                if (!rule.IsEnabled)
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

            foreach (var prompt in duePrompts)
            {
                if (settings.ShowBreakReminders)
                {
                    _notificationService.ShowNotification(prompt.Rule.Title, prompt.Rule.Message);
                }
                BreakDue?.Invoke(this, prompt);
            }
        }

        // 2. Evaluate Application & Website Usage Limits (75%, 90%, 100%)
        var activeByApp = await _usageTracker.GetTodayActiveSecondsByAppAsync(today, ct).ConfigureAwait(false);
        var activeByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);
        var triggeredAlerts = new List<(UsageLimitStatus Status, string Title, string Body, bool IsWarning)>();

        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var rule in _limitRules)
            {
                if (!rule.IsEnabled)
                    continue;

                var usedSec = rule.TargetType == LimitTargetType.Application
                    ? activeByApp.GetValueOrDefault(rule.TargetKey, 0)
                    : activeByDomain.GetValueOrDefault(rule.TargetKey, 0);
                var effectiveLimitSec = rule.EffectiveLimitMinutes * 60.0;
                var ratio = effectiveLimitSec > 0 ? usedSec / effectiveLimitSec : 0.0;
                var newState = ComputeWarningState(ratio);

                if (newState > rule.WarningStateToday)
                {
                    rule.WarningStateToday = newState;
                    rule.LastResetLocalDate = todayStr;

                    await _limitsRepository.UpdateLimitStateAsync(
                        rule.Id,
                        todayStr,
                        rule.ExtraMinutesToday,
                        newState,
                        ct).ConfigureAwait(false);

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
        if (_disposed)
            return;

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        _sync.Dispose();
    }
}
