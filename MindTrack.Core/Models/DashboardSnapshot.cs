using MindTrack.Core.Services;

namespace MindTrack.Core.Models;

public sealed record ForegroundAppInfo(
    int ProcessId,
    string ExecutableName,
    string DisplayName,
    string? ExecutablePath,
    DateTimeOffset ObservedUtc,
    string? IdentityKey = null,
    string? PackageFamilyName = null)
{
    public string EffectiveIdentityKey => !string.IsNullOrWhiteSpace(IdentityKey)
        ? IdentityKey
        : AppIdentityHelper.ComputeIdentityKey(ExecutableName, ExecutablePath, PackageFamilyName);
}

public sealed record TopAppUsageItem(
    long AppId,
    string ExecutableName,
    string DisplayName,
    string? ExecutablePath,
    AppCategory Category,
    long ActiveSeconds,
    double PercentageOfTotal,
    long YesterdayActiveSeconds,
    bool HasYesterdayData);

public sealed record HourlyActivityPoint(
    int Hour,
    long ActiveSeconds,
    long IdleSeconds)
{
    public double ActiveMinutes => Math.Round(ActiveSeconds / 60.0, 1);
    public string Label => $"{Hour:00}:00";
}

public sealed record FocusSummarySnapshot(
    int CompletedSessions,
    long TotalFocusedSeconds,
    int CurrentStreakDays,
    long DailyFocusGoalSeconds);

public sealed record SmartInsightItem(
    string Title,
    string Description,
    string AccentKind);

public sealed class DashboardSnapshot
{
    public DateOnly Date { get; init; }
    public long TotalActiveSeconds { get; init; }
    public long TotalIdleSeconds { get; init; }
    public long TotalElapsedSeconds => TotalActiveSeconds + TotalIdleSeconds;
    public long YesterdayActiveSeconds { get; init; }
    public bool HasYesterdayData { get; init; }
    public long DeltaFromYesterdaySeconds => TotalActiveSeconds - YesterdayActiveSeconds;
    public long DailyGoalSeconds { get; init; }
    public double GoalProgressRatio => DailyGoalSeconds > 0
        ? (double)TotalActiveSeconds / DailyGoalSeconds
        : 0.0;

    public long ProductiveSeconds { get; init; }
    public long EntertainmentSeconds { get; init; }
    public long SocialSeconds { get; init; }
    public long NeutralSeconds { get; init; }
    public long GamingSeconds { get; init; }
    public long EducationSeconds { get; init; }
    public long CommunicationSeconds { get; init; }

    public IReadOnlyList<TopAppUsageItem> TopApplications { get; init; } = [];
    public IReadOnlyList<HourlyActivityPoint> HourlyActivity { get; init; } = [];
    public FocusSummarySnapshot FocusSummary { get; init; } = new(0, 0, 0, 5400);
    public IReadOnlyList<SmartInsightItem> SmartInsights { get; init; } = [];
    public ForegroundAppInfo? CurrentForegroundApp { get; init; }
    public TrackingState TrackingState { get; init; }
    public DateTimeOffset GeneratedAtUtc { get; init; }
}
