namespace MindTrack.Core.Models;

public sealed class UsageSession
{
    public long Id { get; set; }
    public string SessionGroupId { get; set; } = Guid.NewGuid().ToString("N");
    public long AppId { get; set; }
    public string ExecutableName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
    public string? PackageFamilyName { get; set; }
    public string? IdentityKey { get; set; }
    public AppCategory Category { get; set; } = AppCategory.Neutral;
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public string LocalDate { get; set; } = string.Empty;
    public int LocalHour { get; set; }
    public int ActiveSeconds { get; set; }
    public int IdleSeconds { get; set; }
    public SessionEndReason EndReason { get; set; }
    public bool AllowMetricOverwrite { get; set; }

    public int ElapsedSeconds => Math.Max(0, ActiveSeconds) + Math.Max(0, IdleSeconds);
}
