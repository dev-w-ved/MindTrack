namespace MindTrack.Core.Models;

public sealed record DailyTrendPoint(
    DateOnly Date,
    long ActiveSeconds,
    long IdleSeconds,
    long ProductiveSeconds,
    long UnproductiveSeconds)
{
    public double ActiveMinutes => Math.Round(ActiveSeconds / 60.0, 1);
    public string ShortDateLabel => Date.ToString("MMM d");
}

public sealed record CategoryUsageBreakdown(
    AppCategory Category,
    long ActiveSeconds,
    double Percentage);

public sealed record AppAnalyticsSummary(
    long AppId,
    string ExecutableName,
    string DisplayName,
    string? ExecutablePath,
    AppCategory Category,
    long ActiveSeconds,
    long IdleSeconds,
    int SessionCount,
    int LongestSessionSeconds,
    double PercentageOfTotal);

public sealed class AnalyticsReport
{
    public DateOnly FromDate { get; init; }
    public DateOnly ToDate { get; init; }
    public int DayCount { get; init; }
    public long TotalActiveSeconds { get; init; }
    public long TotalIdleSeconds { get; init; }
    public long TotalElapsedSeconds => TotalActiveSeconds + TotalIdleSeconds;
    public long DailyAverageActiveSeconds => DayCount > 0 ? TotalActiveSeconds / DayCount : 0;
    public long ProductiveSeconds { get; init; }
    public long UnproductiveSeconds { get; init; }
    public long NeutralSeconds { get; init; }
    public int TotalSessions { get; init; }
    public FocusSummarySnapshot FocusSummary { get; init; } = new(0, 0, 0, 5400);
    public IReadOnlyList<DailyTrendPoint> DailyTrend { get; init; } = [];
    public IReadOnlyList<CategoryUsageBreakdown> CategoryBreakdown { get; init; } = [];
    public IReadOnlyList<AppAnalyticsSummary> Applications { get; init; } = [];
}

public sealed class ApplicationHistorySnapshot
{
    public required AppRecord App { get; init; }
    public long TodayActiveSeconds { get; init; }
    public long WeekActiveSeconds { get; init; }
    public long MonthActiveSeconds { get; init; }
    public long DailyAverageSeconds { get; init; }
    public int TodaySessions { get; init; }
    public int MonthLaunches { get; init; }
    public int LongestSessionSeconds { get; init; }
    public IReadOnlyList<DailyTrendPoint> DailyHistory { get; init; } = [];
}
