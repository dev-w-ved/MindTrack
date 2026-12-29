using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;

namespace MindTrack.Intelligence.WellbeingScore;

public sealed class GamificationService
{
    private readonly IWellbeingDataRepository _wellbeingData;
    private readonly IUsageRepository _usageRepository;
    private readonly IFocusRepository _focusRepository;

    public GamificationService(
        IWellbeingDataRepository wellbeingData,
        IUsageRepository usageRepository,
        IFocusRepository focusRepository)
    {
        _wellbeingData = wellbeingData;
        _usageRepository = usageRepository;
        _focusRepository = focusRepository;
    }

    public async Task<(IReadOnlyList<AchievementRecord> Achievements, WeeklyChallengeProgress WeeklyChallenge, int FocusStreakDays)> EvaluateAsync(
        DateOnly today,
        UserSettings settings,
        CancellationToken ct = default)
    {
        if (!settings.GamificationEnabled)
        {
            var existingOnly = await _wellbeingData.GetAllAchievementsAsync(ct).ConfigureAwait(false);
            return (
                existingOnly,
                new WeeklyChallengeProgress(
                    "Weekly Focus Habit",
                    "Gamification challenges are currently paused in Insights preferences.",
                    0,
                    3),
                0);
        }

        var monthStart = today.AddDays(-89);
        var weekStart = today.AddDays(-6);

        var focusSessions = await _wellbeingData.GetFocusSessionsRangeAsync(monthStart, today, ct).ConfigureAwait(false);
        var completedFocus = focusSessions.Where(f => f.Status == FocusSessionStatus.Completed).ToList();
        var totalCompletedCount = completedFocus.Count;
        var totalFocusMinutes = (int)(completedFocus.Sum(f => (long)f.CompletedSeconds) / 60);
        var focusStreak = await _focusRepository.GetFocusStreakDaysAsync(today, ct).ConfigureAwait(false);

        var weekStartStr = weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var weekFocusCount = completedFocus.Count(f => string.CompareOrdinal(f.LocalDate, weekStartStr) >= 0);

        var breakHistory = await _wellbeingData.GetBreakHistoryRangeAsync(monthStart, today, ct).ConfigureAwait(false);
        var completedBreaks = breakHistory.Count(b => b.ActionTaken == BreakActionTaken.Completed);

        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var usageRows = await _usageRepository.GetUsageRangeAsync(today.AddDays(-30), today.AddDays(-1), ct).ConfigureAwait(false);
        var dailyGoalSec = Math.Max(60, settings.DailyGoalMinutes * 60L);
        var daysWithinGoal = usageRows
            .Where(r => string.CompareOrdinal(r.LocalDate, todayStr) < 0)
            .GroupBy(r => r.LocalDate)
            .Select(g => g.Sum(x => x.TotalActiveSeconds))
            .Count(totalSec => totalSec >= 300 && totalSec <= dailyGoalSec);

        var existing = (await _wellbeingData.GetAllAchievementsAsync(ct).ConfigureAwait(false))
            .ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);

        var now = DateTimeOffset.UtcNow;

        async Task<AchievementRecord> UpdateBadge(string key, string title, string desc, int current, int target)
        {
            existing.TryGetValue(key, out var prev);
            var unlocked = prev?.UnlockedUtc;
            if (unlocked is null && current >= target)
                unlocked = now;

            var clampedCurrent = unlocked is not null ? target : Math.Min(current, target);
            var record = new AchievementRecord
            {
                Key = key,
                Title = title,
                Description = desc,
                ProgressCurrent = clampedCurrent,
                ProgressTarget = target,
                UnlockedUtc = unlocked
            };
            await _wellbeingData.UpsertAchievementAsync(record, ct).ConfigureAwait(false);
            return record;
        }

        var list = new List<AchievementRecord>
        {
            await UpdateBadge("first_focus", "First Focus Session", "Complete your first Focus Mode session.", totalCompletedCount, 1).ConfigureAwait(false),
            await UpdateBadge("five_hours_focus", "5 Hours of Focus", "Accumulate 5 hours (300 minutes) of completed focus sessions.", totalFocusMinutes, 300).ConfigureAwait(false),
            await UpdateBadge("seven_day_consistency", "Seven-Day Consistency", "Maintain a 7-day completed focus streak.", focusStreak, 7).ConfigureAwait(false),
            await UpdateBadge("reduced_screen_time", "Goal Keeper", "Meet your daily screen-time goal on 3 separate tracked days.", daysWithinGoal, 3).ConfigureAwait(false),
            await UpdateBadge("break_champion", "Break Champion", "Complete 10 mindful break reminders.", completedBreaks, 10).ConfigureAwait(false)
        };

        var challenge = new WeeklyChallengeProgress(
            "Weekly Focus Habit",
            "Complete 3 Focus Mode sessions this week.",
            weekFocusCount,
            3);

        return (list, challenge, focusStreak);
    }
}
