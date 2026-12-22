namespace MindTrack.Core.Models;

public sealed class DailyUsageSummary
{
    public string LocalDate { get; set; } = string.Empty;
    public long AppId { get; set; }
    public string ExecutableName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
    public AppCategory Category { get; set; } = AppCategory.Neutral;
    public long TotalActiveSeconds { get; set; }
    public long TotalIdleSeconds { get; set; }
    public int SessionCount { get; set; }
    public int LongestSessionSeconds { get; set; }
    public DateTimeOffset LastUsedUtc { get; set; }

    public long TotalElapsedSeconds => TotalActiveSeconds + TotalIdleSeconds;
}
