namespace MindTrack.Core.Models;

public sealed class WebsiteRecord
{
    public long Id { get; set; }
    public string Domain { get; set; } = string.Empty;
    public AppCategory Category { get; set; } = AppCategory.Neutral;
    public bool IsCategoryUserAssigned { get; set; }
    public bool IsExcluded { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
}

public sealed class DailyWebsiteSummary
{
    public string LocalDate { get; set; } = string.Empty;
    public long WebsiteId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public AppCategory Category { get; set; }
    public long TotalActiveSeconds { get; set; }
    public int VisitCount { get; set; }
    public DateTimeOffset LastUsedUtc { get; set; }
}

public sealed record BrowserActivityHeartbeat(
    string Domain,
    string BrowserName,
    int ActiveSeconds,
    int VisitDelta,
    DateTimeOffset ObservedUtc);

public sealed record BrowserBridgeStatus(
    bool IsConnected,
    bool IsWebsiteTrackingEnabled,
    string? LastBrowserName,
    string? LastDomain,
    DateTimeOffset? LastHeartbeatUtc,
    bool IsNativeHostRegistered,
    string ExtensionDirectory);
