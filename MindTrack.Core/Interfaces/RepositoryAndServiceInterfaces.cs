using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface IUsageRepository
{
    string? RecoveryNotice => null;
    string? DatabaseDirectory => null;
    Task InitializeAsync(CancellationToken ct = default);
    Task<AppRecord> UpsertApplicationAsync(
        string executableName,
        string displayName,
        string? executablePath,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        CancellationToken ct = default);
    Task<AppRecord> UpsertApplicationAsync(
        string executableName,
        string displayName,
        string? executablePath,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        string? packageFamilyName,
        CancellationToken ct = default) =>
        UpsertApplicationAsync(executableName, displayName, executablePath, defaultCategory, seenUtc, ct);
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
    async Task<RetentionPurgeResult> PurgeHistoryOlderThanWithResultAsync(DateOnly cutoffDate, CancellationToken ct = default)
    {
        await PurgeHistoryOlderThanAsync(cutoffDate, ct).ConfigureAwait(false);
        return new RetentionPurgeResult(true, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    }
    Task DeleteAllUsageHistoryAsync(CancellationToken ct = default);
    Task DeleteAllUsageHistoryAsync(bool deleteBackups, bool deleteLimits, CancellationToken ct = default) =>
        DeleteAllUsageHistoryAsync(ct);
    async Task<DeleteHistoryResult> DeleteAllUsageHistoryWithResultAsync(bool deleteBackups, bool deleteLimits, CancellationToken ct = default)
    {
        await DeleteAllUsageHistoryAsync(deleteBackups, deleteLimits, ct).ConfigureAwait(false);
        return new DeleteHistoryResult(true, 0, Array.Empty<BackupDeletionFailure>());
    }
    Task<bool> RestoreFromBackupAsync(string backupFilePath, CancellationToken ct = default) => Task.FromResult(false);
    Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<UserSettings> GetSettingsAsync(CancellationToken ct = default);
    Task SaveSettingsAsync(UserSettings settings, CancellationToken ct = default);
    Task ResetAllAsync(CancellationToken ct = default);
    Task ResetAllAsync(UserSettings seedSettings, CancellationToken ct = default) => ResetAllAsync(ct);
}

public interface ISettingsService
{
    event EventHandler<UserSettings>? SettingsChanged;
    Task<UserSettings> GetCurrentAsync(CancellationToken ct = default);
    Task<UserSettings> ReloadAsync(CancellationToken ct = default);
    Task<UserSettings> UpdateAsync(Action<UserSettings> mutator, CancellationToken ct = default);
    Task<UserSettings> ResetToDefaultsAsync(CancellationToken ct = default);
}

public interface IUsageTracker : IAsyncDisposable
{
    TrackingState CurrentState { get; }
    ForegroundAppInfo? CurrentApp { get; }
    bool IsPaused { get; }
    bool IsOnBreak => false;
    DateTimeOffset? BreakEndsAtUtc => null;
    FlushResult LastFlushResult => new(FlushStatus.Empty, 0, 0, null);
    PersistenceHealthStatus PersistenceHealth => new(true, false, false, 0, 0, null);
    event EventHandler<TrackingState>? TrackingStateChanged;
    event EventHandler<ForegroundAppInfo?>? CurrentAppChanged;
    event EventHandler? UsageDataFlushed;
    event EventHandler<PersistenceHealthStatus>? PersistenceHealthChanged { add { } remove { } }

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    async Task<FlushResult> StopWithResultAsync(CancellationToken ct = default)
    {
        await StopAsync(ct).ConfigureAwait(false);
        return LastFlushResult;
    }
    Task PauseAsync(CancellationToken ct = default);
    Task ResumeAsync(CancellationToken ct = default);
    Task PauseForMaintenanceAsync(CancellationToken ct = default) => PauseAsync(ct);
    Task ResumeFromMaintenanceAsync(CancellationToken ct = default) => ResumeAsync(ct);
    Task StartBreakAsync(TimeSpan duration, CancellationToken ct = default) => Task.CompletedTask;
    Task EndBreakAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task ResetTrackedStateAfterHistoryDeleteAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task FlushPendingAsync(CancellationToken ct = default);
    async Task<FlushResult> FlushPendingWithResultAsync(CancellationToken ct = default)
    {
        await FlushPendingAsync(ct).ConfigureAwait(false);
        return LastFlushResult;
    }
    void ReloadSettings(UserSettings settings);
    void InvalidateAppCache();
    Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default);
    async Task<long> GetTodayTotalActiveSecondsAsync(DateOnly date, CancellationToken ct = default) =>
        (await GetDashboardSnapshotAsync(date, ct).ConfigureAwait(false)).TotalActiveSeconds;
    Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default);
}

public interface IInsightsService
{
    IReadOnlyList<SmartInsightItem> GenerateDashboardInsights(DashboardSnapshot snapshot);
}
