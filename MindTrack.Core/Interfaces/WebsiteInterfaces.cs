using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface IWebsiteRepository
{
    Task<WebsiteRecord> UpsertWebsiteAsync(string domain, AppCategory defaultCategory, DateTimeOffset seenUtc, CancellationToken ct = default);
    Task UpdateWebsiteCategoryAsync(long websiteId, AppCategory category, bool userAssigned, CancellationToken ct = default);
    Task UpdateWebsiteExclusionAsync(long websiteId, bool isExcluded, CancellationToken ct = default);
    Task<IReadOnlyList<WebsiteRecord>> GetAllWebsitesAsync(CancellationToken ct = default);
    Task RecordWebsiteActivityAsync(long websiteId, string localDate, int localHour, int activeSeconds, int visitDelta, DateTimeOffset observedUtc, CancellationToken ct = default);
    Task<IReadOnlyList<DailyWebsiteSummary>> GetDailyWebsiteUsageAsync(DateOnly date, CancellationToken ct = default);
    Task<IReadOnlyList<DailyWebsiteSummary>> GetWebsiteUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByDomainAsync(DateOnly date, CancellationToken ct = default);
    Task ClearWebsiteHistoryAsync(CancellationToken ct = default);
    Task ClearWebsiteHistoryAsync(bool deleteBackups, CancellationToken ct = default) =>
        ClearWebsiteHistoryAsync(ct);
    async Task<DeleteHistoryResult> ClearWebsiteHistoryWithResultAsync(bool deleteBackups, CancellationToken ct = default)
    {
        await ClearWebsiteHistoryAsync(deleteBackups, ct).ConfigureAwait(false);
        return new DeleteHistoryResult(true, 0, Array.Empty<BackupDeletionFailure>());
    }
}

public interface IBrowserBridgeService : IAsyncDisposable
{
    BrowserBridgeStatus CurrentStatus { get; }
    event EventHandler<BrowserBridgeStatus>? StatusChanged;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    Task PauseForMaintenanceAsync(CancellationToken ct = default) => StopAsync(ct);
    Task ResumeFromMaintenanceAsync(CancellationToken ct = default) => StartAsync(ct);
    void ClearCachedStatus() { }
    bool RegisterNativeMessagingHosts(string? extensionId = null);
    Task<string> ProcessIncomingMessageJsonAsync(string json, CancellationToken ct = default);
}
