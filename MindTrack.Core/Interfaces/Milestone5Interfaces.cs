using MindTrack.Core.Models;

namespace MindTrack.Core.Interfaces;

public interface IWellbeingDataRepository
{
    Task SaveDailyWellbeingScoreAsync(WellbeingScoreRecord score, CancellationToken ct = default);
    Task<IReadOnlyList<WellbeingScoreRecord>> GetWellbeingScoreHistoryAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<IReadOnlyList<AchievementRecord>> GetAllAchievementsAsync(CancellationToken ct = default);
    Task UpsertAchievementAsync(AchievementRecord achievement, CancellationToken ct = default);
    Task<IReadOnlyList<UsageSession>> GetSessionsRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<IReadOnlyList<BreakHistoryRecord>> GetBreakHistoryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
    Task<IReadOnlyList<FocusSessionRecord>> GetFocusSessionsRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default);
}
