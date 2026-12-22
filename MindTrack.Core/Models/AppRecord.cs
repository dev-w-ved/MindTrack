namespace MindTrack.Core.Models;

public sealed class AppRecord
{
    public long Id { get; set; }
    public string ExecutableName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
    public AppCategory Category { get; set; } = AppCategory.Neutral;
    public bool IsCategoryUserAssigned { get; set; }
    public bool IsExcluded { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
}
