namespace MindTrack.Core.Models;

public enum FlushStatus
{
    Persisted = 0,
    Empty = 1,
    TransientFailure = 2,
    PermanentFailure = 3,
    Canceled = 4,
    TimedOut = 5,
    IncompleteClosure = 6
}

public sealed record FlushResult(
    FlushStatus Status,
    int PersistedCount,
    int AttemptCount,
    string? ErrorMessage,
    bool JournaledToDisk = false)
{
    public bool IsSuccess => Status is FlushStatus.Persisted or FlushStatus.Empty;
}

public sealed record PersistenceHealthStatus(
    bool IsDatabaseHealthy,
    bool IsJournalQuotaExceeded,
    bool IsTrackingPausedByPersistenceFailure,
    int UnprotectedSliceCount,
    long UnprotectedActiveSeconds,
    string? WarningMessage);

public sealed record RetentionPurgeResult(
    bool Success,
    int UsageSessionsDeleted,
    int DailyUsageDeleted,
    int WebsiteSessionsDeleted,
    int DailyWebsiteUsageDeleted,
    int FocusSessionsDeleted,
    int BreakHistoryDeleted,
    int WellbeingScoresDeleted,
    int OrphanedAppsDeleted,
    int OrphanedWebsitesDeleted,
    string? ErrorMessage = null)
{
    public int TotalDeleted =>
        UsageSessionsDeleted +
        DailyUsageDeleted +
        WebsiteSessionsDeleted +
        DailyWebsiteUsageDeleted +
        FocusSessionsDeleted +
        BreakHistoryDeleted +
        WellbeingScoresDeleted +
        OrphanedAppsDeleted +
        OrphanedWebsitesDeleted;
}

public sealed record BackupDeletionFailure(string FilePath, string Reason);

public sealed record DeleteHistoryResult(
    bool Success,
    int DeletedFileCount,
    IReadOnlyList<BackupDeletionFailure> FailedFiles,
    string? ErrorMessage = null);
