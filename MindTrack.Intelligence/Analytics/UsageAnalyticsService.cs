using System.Globalization;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;

namespace MindTrack.Intelligence.Analytics;

public sealed class UsageAnalyticsService
{
    private readonly IUsageRepository _usageRepository;

    public UsageAnalyticsService(IUsageRepository usageRepository)
    {
        _usageRepository = usageRepository;
    }

    public async Task<AnalyticsReport> BuildReportAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default)
    {
        if (toDate < fromDate)
            (fromDate, toDate) = (toDate, fromDate);

        var rows = await _usageRepository.GetUsageRangeAsync(fromDate, toDate, ct).ConfigureAwait(false);
        var focusSummary = await _usageRepository.GetFocusSummaryRangeAsync(fromDate, toDate, ct).ConfigureAwait(false);

        var dayMap = new Dictionary<DateOnly, (long Active, long Idle, long Prod, long Unprod)>();
        var appMap = new Dictionary<long, AppAccumulator>();
        var catMap = new Dictionary<AppCategory, long>();

        long totalActive = 0;
        long totalIdle = 0;
        long prodTotal = 0;
        long unprodTotal = 0;
        long neutralTotal = 0;
        int totalSessions = 0;

        foreach (var row in rows)
        {
            var isConstructive = row.Category is AppCategory.Productive or AppCategory.Education;
            var isDistracting = row.Category is AppCategory.Entertainment or AppCategory.Social or AppCategory.Gaming;

            totalActive += row.TotalActiveSeconds;
            totalIdle += row.TotalIdleSeconds;
            totalSessions += row.SessionCount;

            if (isConstructive) prodTotal += row.TotalActiveSeconds;
            else if (isDistracting) unprodTotal += row.TotalActiveSeconds;
            else neutralTotal += row.TotalActiveSeconds;

            catMap[row.Category] = catMap.GetValueOrDefault(row.Category, 0) + row.TotalActiveSeconds;

            if (DateOnly.TryParseExact(row.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                var cur = dayMap.GetValueOrDefault(d);
                dayMap[d] = (
                    cur.Active + row.TotalActiveSeconds,
                    cur.Idle + row.TotalIdleSeconds,
                    cur.Prod + (isConstructive ? row.TotalActiveSeconds : 0),
                    cur.Unprod + (isDistracting ? row.TotalActiveSeconds : 0));
            }

            if (!appMap.TryGetValue(row.AppId, out var acc))
            {
                acc = new AppAccumulator(row.AppId, row.ExecutableName, row.DisplayName, row.ExecutablePath, row.Category);
                appMap[row.AppId] = acc;
            }
            acc.ActiveSeconds += row.TotalActiveSeconds;
            acc.IdleSeconds += row.TotalIdleSeconds;
            acc.SessionCount += row.SessionCount;
            if (row.LongestSessionSeconds > acc.LongestSessionSeconds)
                acc.LongestSessionSeconds = row.LongestSessionSeconds;
        }

        var trend = new List<DailyTrendPoint>();
        for (var d = fromDate; d <= toDate; d = d.AddDays(1))
        {
            var bucket = dayMap.GetValueOrDefault(d);
            trend.Add(new DailyTrendPoint(d, bucket.Active, bucket.Idle, bucket.Prod, bucket.Unprod));
        }

        var categories = catMap
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new CategoryUsageBreakdown(
                kv.Key,
                kv.Value,
                totalActive > 0 ? (double)kv.Value / totalActive * 100.0 : 0.0))
            .ToList();

        var apps = appMap.Values
            .Where(a => a.ActiveSeconds > 0)
            .OrderByDescending(a => a.ActiveSeconds)
            .Select(a => new AppAnalyticsSummary(
                a.AppId,
                a.ExecutableName,
                a.DisplayName,
                a.ExecutablePath,
                a.Category,
                a.ActiveSeconds,
                a.IdleSeconds,
                a.SessionCount,
                a.LongestSessionSeconds,
                totalActive > 0 ? (double)a.ActiveSeconds / totalActive * 100.0 : 0.0))
            .ToList();

        return new AnalyticsReport
        {
            FromDate = fromDate,
            ToDate = toDate,
            DayCount = trend.Count,
            TotalActiveSeconds = totalActive,
            TotalIdleSeconds = totalIdle,
            ProductiveSeconds = prodTotal,
            UnproductiveSeconds = unprodTotal,
            NeutralSeconds = neutralTotal,
            TotalSessions = totalSessions,
            FocusSummary = focusSummary,
            DailyTrend = trend,
            CategoryBreakdown = categories,
            Applications = apps
        };
    }

    public async Task<ApplicationHistorySnapshot> BuildApplicationHistoryAsync(
        AppRecord app,
        DateOnly today,
        int historyDays = 30,
        CancellationToken ct = default)
    {
        var safeDays = Math.Max(1, historyDays);
        var fromDate = today.AddDays(-(safeDays - 1));
        var weekStart = today.AddDays(-6);
        var rows = await _usageRepository.GetApplicationDailyHistoryAsync(app.Id, fromDate, today, ct).ConfigureAwait(false);

        var byDate = new Dictionary<DateOnly, DailyUsageSummary>();
        long todayActive = 0;
        long weekActive = 0;
        long monthActive = 0;
        int todaySessions = 0;
        int monthLaunches = 0;
        int longestSession = 0;
        int activeDays = 0;

        foreach (var row in rows)
        {
            monthActive += row.TotalActiveSeconds;
            monthLaunches += row.SessionCount;
            if (row.LongestSessionSeconds > longestSession)
                longestSession = row.LongestSessionSeconds;
            if (row.TotalActiveSeconds > 0)
                activeDays++;

            if (DateOnly.TryParseExact(row.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                byDate[d] = row;
                if (d == today)
                {
                    todayActive = row.TotalActiveSeconds;
                    todaySessions = row.SessionCount;
                }
                if (d >= weekStart)
                {
                    weekActive += row.TotalActiveSeconds;
                }
            }
        }

        var history = new List<DailyTrendPoint>(safeDays);
        for (var d = fromDate; d <= today; d = d.AddDays(1))
        {
            byDate.TryGetValue(d, out var r);
            history.Add(new DailyTrendPoint(
                d,
                r?.TotalActiveSeconds ?? 0,
                r?.TotalIdleSeconds ?? 0,
                0,
                0));
        }

        var dailyAvg = activeDays > 0 ? monthActive / activeDays : 0;

        return new ApplicationHistorySnapshot
        {
            App = app,
            TodayActiveSeconds = todayActive,
            WeekActiveSeconds = weekActive,
            MonthActiveSeconds = monthActive,
            DailyAverageSeconds = dailyAvg,
            TodaySessions = todaySessions,
            MonthLaunches = monthLaunches,
            LongestSessionSeconds = longestSession,
            DailyHistory = history
        };
    }

    private sealed class AppAccumulator
    {
        public AppAccumulator(long appId, string exe, string display, string? path, AppCategory category)
        {
            AppId = appId;
            ExecutableName = exe;
            DisplayName = display;
            ExecutablePath = path;
            Category = category;
        }

        public long AppId { get; }
        public string ExecutableName { get; }
        public string DisplayName { get; }
        public string? ExecutablePath { get; }
        public AppCategory Category { get; }
        public long ActiveSeconds { get; set; }
        public long IdleSeconds { get; set; }
        public int SessionCount { get; set; }
        public int LongestSessionSeconds { get; set; }
    }
}
