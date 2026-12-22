namespace MindTrack.Core.Models;

public enum FocusEnforcementMode
{
    Strict = 0,
    Flexible = 1
}

public enum FocusSessionStatus
{
    Active = 0,
    Completed = 1,
    Cancelled = 2
}

public enum LimitTargetType
{
    Application = 0,
    Website = 1
}

public enum LimitWarningState
{
    None = 0,
    Warn75 = 1,
    Warn90 = 2,
    Reached100 = 3
}

public enum BreakKind
{
    EyeCare = 0,
    Movement = 1,
    Hydration = 2,
    LongSession = 3,
    Custom = 4
}

public enum BreakActionTaken
{
    Completed = 0,
    Snoozed = 1,
    Dismissed = 2
}

public sealed class FocusSessionRecord
{
    public long Id { get; set; }
    public string LocalDate { get; set; } = string.Empty;
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset? EndUtc { get; set; }
    public int PlannedSeconds { get; set; }
    public int CompletedSeconds { get; set; }
    public string Objective { get; set; } = string.Empty;
    public FocusSessionStatus Status { get; set; }
    public FocusEnforcementMode Mode { get; set; }
    public int BlockedAttempts { get; set; }
}

public sealed class FocusSessionConfig
{
    public int DurationMinutes { get; set; } = 25;
    public int BreakMinutes { get; set; } = 5;
    public string Objective { get; set; } = "Deep Focus";
    public FocusEnforcementMode EnforcementMode { get; set; } = FocusEnforcementMode.Strict;
    public IReadOnlyList<string> BlockedExecutables { get; set; } = [];
    public IReadOnlyList<string> BlockedWebsites { get; set; } = [];
}

public sealed record FocusRuntimeState(
    bool IsRunning,
    bool IsPaused,
    bool IsInPostFocusBreak,
    int RemainingSeconds,
    int PlannedSeconds,
    double Progress,
    string Objective,
    FocusEnforcementMode EnforcementMode,
    int BlockedAttempts,
    IReadOnlyList<string> BlockedExecutables,
    IReadOnlyList<string>? BlockedWebsites = null);

public sealed class UsageLimitRule
{
    public long Id { get; set; }
    public LimitTargetType TargetType { get; set; }
    public string TargetKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int DailyLimitMinutes { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int ExtraMinutesToday { get; set; }
    public string LastResetLocalDate { get; set; } = string.Empty;
    public LimitWarningState WarningStateToday { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }

    public int EffectiveLimitMinutes => Math.Max(1, DailyLimitMinutes + Math.Max(0, ExtraMinutesToday));
}

public sealed record UsageLimitStatus(
    UsageLimitRule Rule,
    long UsedSecondsToday,
    double UsageRatio,
    LimitWarningState WarningState);

public sealed class BreakRule
{
    public long Id { get; set; }
    public BreakKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int IntervalMinutes { get; set; } = 20;
    public int BreakDurationSeconds { get; set; } = 20;
    public bool IsEnabled { get; set; } = true;
}

public sealed class BreakHistoryRecord
{
    public long Id { get; set; }
    public long? RuleId { get; set; }
    public BreakKind BreakKind { get; set; }
    public string Title { get; set; } = string.Empty;
    public string LocalDate { get; set; } = string.Empty;
    public DateTimeOffset TriggeredUtc { get; set; }
    public BreakActionTaken ActionTaken { get; set; }
    public int DurationSeconds { get; set; }
}

public sealed record ActiveBreakPrompt(
    BreakRule Rule,
    DateTimeOffset TriggeredUtc);
