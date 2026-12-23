using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface IUsageRepository
{
    string? RecoveryNotice => null;
    Task InitializeAsync(CancellationToken ct = default);
    Task<AppRecord> UpsertApplicationAsync(
        string executableName,
        string displayName,
        string? executablePath,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        CancellationToken ct = default);
    Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default);
    Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default);
    Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default);
    Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default);
    Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default);
    Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default);
    Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default);
    Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default);
    Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default);
    Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default);
    Task DeleteAllUsageHistoryAsync(CancellationToken ct = default);
    Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<UserSettings> GetSettingsAsync(CancellationToken ct = default);
    Task SaveSettingsAsync(UserSettings settings, CancellationToken ct = default);
    Task ResetAllAsync(CancellationToken ct = default);
}

public interface IUsageTracker : IAsyncDisposable
{
    TrackingState CurrentState { get; }
    ForegroundAppInfo? CurrentApp { get; }
    bool IsPaused { get; }
    event EventHandler<TrackingState>? TrackingStateChanged;
    event EventHandler<ForegroundAppInfo?>? CurrentAppChanged;
    event EventHandler? UsageDataFlushed;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    Task PauseAsync(CancellationToken ct = default);
    Task ResumeAsync(CancellationToken ct = default);
    Task FlushPendingAsync(CancellationToken ct = default);
    void ReloadSettings(UserSettings settings);
    void InvalidateAppCache();
    Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default);
}

public interface IInsightsService
{
    IReadOnlyList<SmartInsightItem> GenerateDashboardInsights(DashboardSnapshot snapshot);
}
