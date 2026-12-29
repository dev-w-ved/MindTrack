using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Intelligence.Predictions;
using MindTrack.Intelligence.WellbeingScore;

namespace MindTrack.Intelligence.Analytics;

public sealed class InsightsHubOrchestrator : IDisposable
{
    private readonly IUsageRepository _usageRepository;
    private readonly IWebsiteRepository _websiteRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ISettingsService _settingsService;
    private readonly bool _ownsSettingsService;
    private readonly IWellbeingDataRepository _wellbeingData;
    private readonly GamificationService _gamificationService;
    private readonly PredictiveAnalyticsService _predictiveService;

    public InsightsHubOrchestrator(
        IUsageRepository usageRepository,
        IWebsiteRepository websiteRepository,
        ISettingsRepository settingsRepository,
        IWellbeingDataRepository wellbeingData,
        GamificationService gamificationService,
        PredictiveAnalyticsService predictiveService,
        ISettingsService? settingsService = null)
    {
        _usageRepository = usageRepository;
        _websiteRepository = websiteRepository;
        _settingsRepository = settingsRepository;
        _settingsService = settingsService ?? new SettingsService(settingsRepository);
        _ownsSettingsService = settingsService is null;
        _wellbeingData = wellbeingData;
        _gamificationService = gamificationService;
        _predictiveService = predictiveService;
    }

    public async Task<InsightsHubReport> BuildHubReportAsync(
        DateOnly today,
        DashboardSnapshot liveTodaySnapshot,
        CancellationToken ct = default)
    {
        var settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
        var monthStart = today.AddDays(-29);
        var twoWeeksStart = today.AddDays(-13);
        var weekStart = today.AddDays(-6);

        var rangeUsage = await _usageRepository.GetUsageRangeAsync(twoWeeksStart, today, ct).ConfigureAwait(false);
        var sessions14d = await _wellbeingData.GetSessionsRangeAsync(twoWeeksStart, today, ct).ConfigureAwait(false);
        var focus7d = await _wellbeingData.GetFocusSessionsRangeAsync(weekStart, today, ct).ConfigureAwait(false);
        var breaksToday = await _wellbeingData.GetBreakHistoryRangeAsync(today, today, ct).ConfigureAwait(false);
        var websitesToday = await _websiteRepository.GetDailyWebsiteUsageAsync(today, ct).ConfigureAwait(false);

        // 1. Sleep & Digital Routine analysis
        var routine = AnalyzeRoutine(today, twoWeeksStart, settings, sessions14d);

        // 2. Wellbeing Score (Today + Persistence when activity exists + 30-day history)
        var todayScore = await ComputeAndSaveTodayScoreAsync(today, liveTodaySnapshot, settings, breaksToday, routine.TodayLateNightSeconds, ct).ConfigureAwait(false);
        var scoreHistory = await _wellbeingData.GetWellbeingScoreHistoryAsync(monthStart, today, ct).ConfigureAwait(false);

        var yesterdayStr = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var yesterdayScore = scoreHistory.FirstOrDefault(s => string.Equals(s.LocalDate, yesterdayStr, StringComparison.Ordinal))?.Score;
        int? scoreDelta = liveTodaySnapshot.TotalActiveSeconds > 0 && yesterdayScore.HasValue
            ? todayScore.Score - yesterdayScore.Value
            : null;

        var weekStartStr = weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var weekScores = scoreHistory.Where(s => string.CompareOrdinal(s.LocalDate, weekStartStr) >= 0 && s.Score > 0).ToList();
        var weeklyAvg = weekScores.Count > 0 ? weekScores.Average(s => s.Score) : todayScore.Score;

        var wellbeingSummary = new WellbeingScoreSummary
        {
            Today = todayScore,
            YesterdayScore = yesterdayScore,
            ScoreDelta = scoreDelta,
            WeeklyAverageScore = Math.Round(weeklyAvg, 1),
            MonthlyTrend = scoreHistory
        };

        // 3. Predictive Forecast (honest baseline check)
        var prediction = _predictiveService.BuildForecast(
            today,
            liveTodaySnapshot.TotalActiveSeconds,
            rangeUsage,
            Math.Max(60, settings.DailyGoalMinutes * 60L));

        // 4. Smart Insights & Recommendations (strictly factual)
        var insights = BuildSmartInsights(
            today,
            liveTodaySnapshot,
            rangeUsage,
            sessions14d,
            focus7d,
            websitesToday,
            routine);

        // 5. Optional Gamification
        var (achievements, weeklyChallenge, focusStreak) = await _gamificationService
            .EvaluateAsync(today, settings, ct)
            .ConfigureAwait(false);

        return new InsightsHubReport
        {
            Wellbeing = wellbeingSummary,
            Prediction = prediction,
            Routine = routine,
            Insights = insights,
            Achievements = achievements,
            WeeklyChallenge = weeklyChallenge,
            FocusStreakDays = focusStreak
        };
    }

    private async Task<WellbeingScoreRecord> ComputeAndSaveTodayScoreAsync(
        DateOnly today,
        DashboardSnapshot snapshot,
        UserSettings settings,
        IReadOnlyList<BreakHistoryRecord> breaksToday,
        long todayLateNightSeconds,
        CancellationToken ct)
    {
        var yesterdayStr = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var history = await _wellbeingData.GetWellbeingScoreHistoryAsync(today.AddDays(-1), today.AddDays(-1), ct).ConfigureAwait(false);
        var yesterdayRecord = history.FirstOrDefault(h => string.Equals(h.LocalDate, yesterdayStr, StringComparison.Ordinal));

        var productive = snapshot.ProductiveSeconds + snapshot.EducationSeconds;
        var distracting = snapshot.EntertainmentSeconds + snapshot.SocialSeconds + snapshot.GamingSeconds;
        var completedBreaks = breaksToday.Count(b => b.ActionTaken == BreakActionTaken.Completed);
        var dismissedBreaks = breaksToday.Count(b => b.ActionTaken == BreakActionTaken.Dismissed);

        var score = WellbeingScoreCalculator.ComputeDailyScore(
            today,
            snapshot.TotalActiveSeconds,
            Math.Max(60, settings.DailyGoalMinutes * 60L),
            productive,
            distracting,
            snapshot.FocusSummary.TotalFocusedSeconds,
            Math.Max(60, settings.DailyFocusGoalMinutes * 60L),
            completedBreaks,
            dismissedBreaks,
            todayLateNightSeconds,
            yesterdayRecord);

        if (snapshot.TotalActiveSeconds > 0)
        {
            await _wellbeingData.SaveDailyWellbeingScoreAsync(score, ct).ConfigureAwait(false);
        }
        return score;
    }

    private static RoutineSummary AnalyzeRoutine(
        DateOnly today,
        DateOnly start14d,
        UserSettings settings,
        IReadOnlyList<UsageSession> sessions14d)
    {
        var bedtime = new TimeOnly(Math.Clamp(settings.BedtimeHour, 0, 23), Math.Clamp(settings.BedtimeMinute, 0, 59));
        var wakeup = new TimeOnly(Math.Clamp(settings.WakeUpHour, 0, 23), Math.Clamp(settings.WakeUpMinute, 0, 59));

        var lateByDate = new Dictionary<DateOnly, long>();
        var trackedDates = new HashSet<DateOnly>();

        foreach (var s in sessions14d)
        {
            if (s.ActiveSeconds <= 0)
                continue;

            var localStart = s.StartUtc.ToLocalTime();
            var d = DateOnly.FromDateTime(localStart.DateTime);
            trackedDates.Add(d);

            var t = TimeOnly.FromDateTime(localStart.DateTime);
            if (IsOutsidePreferredHours(t, bedtime, wakeup))
            {
                lateByDate[d] = lateByDate.GetValueOrDefault(d, 0) + s.ActiveSeconds;
            }
        }

        var todayLate = lateByDate.GetValueOrDefault(today, 0);
        var weekStart = today.AddDays(-6);
        var prevWeekStart = today.AddDays(-13);

        var thisWeekLate = lateByDate.Where(kv => kv.Key >= weekStart && kv.Key <= today).Sum(kv => kv.Value);
        var lastWeekLate = lateByDate.Where(kv => kv.Key >= prevWeekStart && kv.Key < weekStart).Sum(kv => kv.Value);

        var consistentDays = trackedDates.Count(d => lateByDate.GetValueOrDefault(d, 0) <= 900);
        var consistencyPct = trackedDates.Count > 0 ? (double)consistentDays / trackedDates.Count * 100.0 : 100.0;

        string note;
        if (trackedDates.Count < 2)
        {
            note = $"Monitoring usage between {bedtime:HH:mm} and {wakeup:HH:mm}. More multi-day trends appear after 2+ days.";
        }
        else if (lastWeekLate >= 300)
        {
            var pctChange = (int)Math.Round(((double)(thisWeekLate - lastWeekLate) / lastWeekLate) * 100.0);
            note = pctChange > 0
                ? $"Late-night usage after {bedtime:HH:mm} increased by {pctChange}% compared to last week."
                : $"Late-night usage after {bedtime:HH:mm} decreased by {Math.Abs(pctChange)}% compared to last week.";
        }
        else
        {
            note = $"You maintained your preferred {bedtime:HH:mm}–{wakeup:HH:mm} rest schedule on {consistencyPct:0}% of tracked days.";
        }

        return new RoutineSummary
        {
            Bedtime = bedtime,
            WakeUpTime = wakeup,
            TodayLateNightSeconds = todayLate,
            ThisWeekLateNightSeconds = thisWeekLate,
            LastWeekLateNightSeconds = lastWeekLate,
            ConsistencyPercent = Math.Round(consistencyPct, 0),
            SummaryNote = note
        };
    }

    public static bool IsOutsidePreferredHours(TimeOnly current, TimeOnly bedtime, TimeOnly wakeup)
    {
        // Normal overnight sleep schedule (e.g. 23:00 -> 07:00)
        if (bedtime > wakeup)
            return current >= bedtime || current < wakeup;

        // Daytime rest schedule
        return current >= bedtime && current < wakeup;
    }

    private static IReadOnlyList<SmartInsightItem> BuildSmartInsights(
        DateOnly today,
        DashboardSnapshot snapshot,
        IReadOnlyList<DailyUsageSummary> usage14d,
        IReadOnlyList<UsageSession> sessions14d,
        IReadOnlyList<FocusSessionRecord> focus7d,
        IReadOnlyList<DailyWebsiteSummary> websitesToday,
        RoutineSummary routine)
    {
        if (snapshot.TotalActiveSeconds < 60 && usage14d.Count == 0)
        {
            return
            [
                new SmartInsightItem(
                    "Gathering Baseline",
                    "Keep using your computer normally. Genuine habit insights and patterns appear once at least 1 minute of activity is recorded.",
                    "Neutral")
            ];
        }

        var list = new List<SmartInsightItem>();

        if (snapshot.TopApplications.Count > 0)
        {
            var top = snapshot.TopApplications[0];
            list.Add(new SmartInsightItem(
                "Most Used Application",
                $"{top.DisplayName} leads today at {DurationFormatter.FormatCompact(top.ActiveSeconds)} ({top.PercentageOfTotal:0}% of active time).",
                "Primary"));
        }

        if (websitesToday.Count > 0)
        {
            var topSite = websitesToday[0];
            list.Add(new SmartInsightItem(
                "Top Website Today",
                $"{topSite.Domain} accounts for {DurationFormatter.FormatCompact(topSite.TotalActiveSeconds)} across {topSite.VisitCount} visit(s).",
                "Secondary"));
        }

        var distracting = snapshot.TopApplications
            .Where(a => a.Category is AppCategory.Entertainment or AppCategory.Social or AppCategory.Gaming)
            .OrderByDescending(a => a.ActiveSeconds)
            .FirstOrDefault();

        if (distracting is not null && distracting.ActiveSeconds >= 300)
        {
            list.Add(new SmartInsightItem(
                "Top Distraction Source",
                $"{distracting.DisplayName} ({distracting.Category}) has {DurationFormatter.FormatCompact(distracting.ActiveSeconds)} active today.",
                "Warning"));
        }

        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var todaySessions = sessions14d.Where(s => string.Equals(s.LocalDate, todayStr, StringComparison.Ordinal)).ToList();
        if (todaySessions.Count >= 3 && snapshot.TotalActiveSeconds >= 600)
        {
            var uniqueSwitches = todaySessions.Select(s => s.SessionGroupId).Distinct().Count();
            var hours = Math.Max(0.25, snapshot.TotalActiveSeconds / 3600.0);
            var perHour = (int)Math.Round(uniqueSwitches / hours);
            list.Add(new SmartInsightItem(
                "App Switching Frequency",
                $"Recorded {uniqueSwitches} session switches today (~{perHour} switches per active hour).",
                "Neutral"));
        }

        var peakHour = snapshot.HourlyActivity.Where(h => h.ActiveSeconds >= 120).OrderByDescending(h => h.ActiveSeconds).FirstOrDefault();
        if (peakHour is not null)
        {
            var start = new DateTime(2000, 1, 1, peakHour.Hour, 0, 0).ToString("h tt");
            var end = new DateTime(2000, 1, 1, (peakHour.Hour + 1) % 24, 0, 0).ToString("h tt");
            list.Add(new SmartInsightItem(
                "Peak Activity Window",
                $"Highest active window today: {start} – {end} ({DurationFormatter.FormatCompact(peakHour.ActiveSeconds)}).",
                "Secondary"));
        }

        var completedFocus = focus7d.Count(f => f.Status == FocusSessionStatus.Completed);
        if (completedFocus > 0)
        {
            var focusTotalSec = focus7d.Where(f => f.Status == FocusSessionStatus.Completed).Sum(f => (long)f.CompletedSeconds);
            list.Add(new SmartInsightItem(
                "Focus Consistency",
                $"Completed {completedFocus} Focus Mode session(s) totaling {DurationFormatter.FormatCompact(focusTotalSec)} over the last 7 days.",
                "Success"));
        }

        if (routine.TodayLateNightSeconds >= 900)
        {
            list.Add(new SmartInsightItem(
                "Late-Night Activity",
                $"You've logged {DurationFormatter.FormatCompact(routine.TodayLateNightSeconds)} outside your preferred rest hours today.",
                "Warning"));
        }

        return list.Take(6).ToList();
    }

    public void Dispose()
    {
        if (_ownsSettingsService && _settingsService is IDisposable disposable)
            disposable.Dispose();
    }
}
