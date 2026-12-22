using System.Globalization;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Intelligence.Predictions;

public sealed class PredictiveAnalyticsService
{
    public PredictiveForecast BuildForecast(
        DateOnly today,
        long todayActiveSeconds,
        IReadOnlyList<DailyUsageSummary> last14DaysRows,
        long dailyGoalSeconds)
    {
        var totalsByDate = last14DaysRows
            .GroupBy(r => r.LocalDate)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(x => x.TotalActiveSeconds),
                StringComparer.Ordinal);

        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var historicalDays = totalsByDate
            .Where(kv => !string.Equals(kv.Key, todayStr, StringComparison.Ordinal) && kv.Value >= 900)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();

        if (historicalDays.Count < 3)
        {
            return new PredictiveForecast
            {
                HasSufficientData = false,
                TrackedDaysCount = historicalDays.Count,
                StatusMessage = $"Insufficient historical baseline: predictions require at least 3 prior days with 15+ min tracked (currently {historicalDays.Count} day(s))."
            };
        }

        var avgDaily = historicalDays.Average(d => (double)d.Value);
        var nowLocal = DateTime.Now;
        var dayFractionElapsed = Math.Clamp((nowLocal.TimeOfDay.TotalHours - 6.0) / 16.0, 0.15, 1.0);
        var paceProjection = todayActiveSeconds / dayFractionElapsed;

        // Blend historical daily average with today's observed pace so estimates stay realistic early in the day.
        var expectedToday = (long)Math.Round((avgDaily * (1.0 - (0.55 * dayFractionElapsed))) + (paceProjection * (0.55 * dayFractionElapsed)));
        expectedToday = Math.Max(todayActiveSeconds, expectedToday);

        // Weekly estimate: recorded so far in last 7 days ending today + remaining days projected at historical avg
        var weekStart = today.AddDays(-6);
        var recordedWeekSoFar = totalsByDate
            .Where(kv => DateOnly.TryParseExact(kv.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d >= weekStart && d <= today)
            .Sum(kv => kv.Value);
        var expectedWeekly = (long)Math.Round((double)Math.Max(recordedWeekSoFar, (recordedWeekSoFar - todayActiveSeconds) + expectedToday));

        // Goal exceed probability from historical standard deviation + projected margin
        var variance = historicalDays.Average(d => Math.Pow(d.Value - avgDaily, 2));
        var stdDev = Math.Max(900.0, Math.Sqrt(variance));

        int exceedProb;
        if (todayActiveSeconds >= dailyGoalSeconds)
        {
            exceedProb = 100;
        }
        else
        {
            var z = (expectedToday - dailyGoalSeconds) / stdDev;
            var logistic = 1.0 / (1.0 + Math.Exp(-1.8 * z));
            exceedProb = Math.Clamp((int)Math.Round(logistic * 100.0), 1, 99);
        }

        // Trend direction comparing recent 3 historical days vs earlier historical days
        var trendDir = "Steady";
        if (historicalDays.Count >= 6)
        {
            var recentAvg = historicalDays.TakeLast(3).Average(d => d.Value);
            var earlierAvg = historicalDays.Take(historicalDays.Count - 3).Average(d => d.Value);
            if (recentAvg > earlierAvg * 1.10) trendDir = "Increasing";
            else if (recentAvg < earlierAvg * 0.90) trendDir = "Decreasing";
        }

        return new PredictiveForecast
        {
            HasSufficientData = true,
            TrackedDaysCount = historicalDays.Count,
            StatusMessage = $"Estimated from {historicalDays.Count} historical days + today's pace (clearly distinct from recorded totals).",
            ExpectedDailyActiveSeconds = expectedToday,
            ExpectedWeeklyActiveSeconds = expectedWeekly,
            ExceedDailyGoalProbabilityPercent = exceedProb,
            UsageTrendDirection = trendDir
        };
    }
}
