using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface INotificationService
{
    void ShowNotification(string title, string message, bool isWarning = false);
}

public interface IWindowBlocker
{
    bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName);
}

public interface IFocusRepository
{
    Task<long> SaveFocusSessionAsync(FocusSessionRecord session, CancellationToken ct = default);
    Task UpdateFocusSessionAsync(FocusSessionRecord session, CancellationToken ct = default) => Task.CompletedTask;
    Task DeleteFocusSessionAsync(long sessionId, CancellationToken ct = default) => Task.CompletedTask;
    Task<int> RecoverInterruptedFocusSessionsAsync(CancellationToken ct = default) => Task.FromResult(0);
    Task<IReadOnlyList<FocusSessionRecord>> GetRecentFocusSessionsAsync(int count = 20, CancellationToken ct = default);
    Task<int> GetFocusStreakDaysAsync(DateOnly today, CancellationToken ct = default);
}

public interface ILimitsRepository
{
    Task<IReadOnlyList<UsageLimitRule>> GetAllLimitsAsync(CancellationToken ct = default);
    Task<UsageLimitRule> UpsertLimitAsync(UsageLimitRule rule, CancellationToken ct = default);
    Task DeleteLimitAsync(long limitId, CancellationToken ct = default);
    Task UpdateLimitStateAsync(long limitId, string resetDate, int extraMinutesToday, LimitWarningState warningState, CancellationToken ct = default);
    Task ResetDailyStatesIfNeededAsync(string todayLocalDate, CancellationToken ct = default);
}

public interface IBreaksRepository
{
    Task<IReadOnlyList<BreakRule>> GetAllBreakRulesAsync(CancellationToken ct = default);
    Task<BreakRule> UpsertBreakRuleAsync(BreakRule rule, CancellationToken ct = default);
    Task DeleteBreakRuleAsync(long ruleId, CancellationToken ct = default);
    Task RecordBreakActionAsync(BreakHistoryRecord record, CancellationToken ct = default);
    Task<IReadOnlyList<BreakHistoryRecord>> GetRecentBreakHistoryAsync(int count = 30, CancellationToken ct = default);
}

public interface IFocusManager : IAsyncDisposable
{
    FocusRuntimeState CurrentState { get; }
    event EventHandler<FocusRuntimeState>? StateChanged;
    event EventHandler<string>? DistractionDetected;

    Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default);
    void PauseFocus();
    void ResumeFocus();
    Task StopFocusAsync(bool completed = false, CancellationToken ct = default);
    Task FlushCheckpointAsync(CancellationToken ct = default) => Task.CompletedTask;
}

public interface IWellbeingMonitor : IAsyncDisposable
{
    event EventHandler<ActiveBreakPrompt>? BreakDue;
    event EventHandler<UsageLimitStatus>? LimitAlertTriggered;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    Task PauseForMaintenanceAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task ResumeFromMaintenanceAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<IReadOnlyList<UsageLimitStatus>> GetCurrentLimitStatusesAsync(CancellationToken ct = default);
    IReadOnlyDictionary<long, int> GetBreakSecondsRemainingSnapshot();
    Task SnoozeBreakAsync(long ruleId, int snoozeMinutes = 5, CancellationToken ct = default);
    Task CompleteBreakAsync(long ruleId, CancellationToken ct = default);
    Task DismissBreakAsync(long ruleId, CancellationToken ct = default);
    Task TriggerManualBreakAsync(long ruleId, CancellationToken ct = default);
    Task GrantExtraTimeAsync(long limitId, int extraMinutes = 15, CancellationToken ct = default);
    Task ReloadRulesAsync(CancellationToken ct = default);
}
