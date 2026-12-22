namespace MindTrack.Core.Models;

public sealed class WellbeingScoreRecord
{
    public string LocalDate { get; set; } = string.Empty;
    public int Score { get; set; }
    public int GoalAdherencePoints { get; set; }
    public int ProductivityPoints { get; set; }
    public int FocusPoints { get; set; }
    public int BreakPoints { get; set; }
    public int RoutinePoints { get; set; }
    public string Explanation { get; set; } = string.Empty;
    public DateTimeOffset ComputedUtc { get; set; }
}

public sealed class WellbeingScoreSummary
{
    public required WellbeingScoreRecord Today { get; init; }
    public int? YesterdayScore { get; init; }
    public int? ScoreDelta { get; init; }
    public double WeeklyAverageScore { get; init; }
    public IReadOnlyList<WellbeingScoreRecord> MonthlyTrend { get; init; } = [];
}

public sealed class PredictiveForecast
{
    public bool HasSufficientData { get; init; }
    public int TrackedDaysCount { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public long ExpectedDailyActiveSeconds { get; init; }
    public long ExpectedWeeklyActiveSeconds { get; init; }
    public int ExceedDailyGoalProbabilityPercent { get; init; }
    public string UsageTrendDirection { get; init; } = "Steady";
}

public sealed class RoutineSummary
{
    public TimeOnly Bedtime { get; init; }
    public TimeOnly WakeUpTime { get; init; }
    public long TodayLateNightSeconds { get; init; }
    public long ThisWeekLateNightSeconds { get; init; }
    public long LastWeekLateNightSeconds { get; init; }
    public double ConsistencyPercent { get; init; }
    public string SummaryNote { get; init; } = string.Empty;
}

public sealed class AchievementRecord
{
    public string Key { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset? UnlockedUtc { get; set; }
    public int ProgressCurrent { get; set; }
    public int ProgressTarget { get; set; }
    public bool IsUnlocked => UnlockedUtc.HasValue;
}

public sealed record WeeklyChallengeProgress(
    string Title,
    string Description,
    int Current,
    int Target)
{
    public double Ratio => Target > 0 ? Math.Clamp((double)Current / Target, 0, 1) : 0;
}

public sealed class InsightsHubReport
{
    public required WellbeingScoreSummary Wellbeing { get; init; }
    public required PredictiveForecast Prediction { get; init; }
    public required RoutineSummary Routine { get; init; }
    public IReadOnlyList<SmartInsightItem> Insights { get; init; } = [];
    public IReadOnlyList<AchievementRecord> Achievements { get; init; } = [];
    public WeeklyChallengeProgress? WeeklyChallenge { get; init; }
    public int FocusStreakDays { get; init; }
}
