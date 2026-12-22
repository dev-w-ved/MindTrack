using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Intelligence;

/// <summary>
/// Generates genuine, data-backed observations from recorded application usage.
/// Never generates fabricated insights when historical or active data is insufficient.
/// </summary>
public sealed class Milestone1InsightsService : IInsightsService
{
    public IReadOnlyList<SmartInsightItem> GenerateDashboardInsights(DashboardSnapshot snapshot)
    {
        if (snapshot.TotalActiveSeconds < 60)
        {
            return
            [
                new SmartInsightItem(
                    "Collecting Activity",
                    "Keep using your computer as usual — MindTrack surfaces real habit insights once at least 1 minute of active usage is recorded.",
                    "Neutral")
            ];
        }

        var insights = new List<SmartInsightItem>();

        if (snapshot.TopApplications.Count > 0)
        {
            var top = snapshot.TopApplications[0];
            insights.Add(new SmartInsightItem(
                "Primary Focus Today",
                $"{top.DisplayName} is your most-used application today ({DurationFormatter.FormatCompact(top.ActiveSeconds)}, {top.PercentageOfTotal:0}% of active time).",
                "Primary"));
        }

        if (snapshot.HasYesterdayData && snapshot.YesterdayActiveSeconds >= 60)
        {
            var delta = snapshot.DeltaFromYesterdaySeconds;
            if (Math.Abs(delta) >= 300)
            {
                var direction = delta > 0 ? "more" : "less";
                insights.Add(new SmartInsightItem(
                    "Day-over-Day Shift",
                    $"You have recorded {DurationFormatter.FormatCompact(Math.Abs(delta))} {direction} active screen time today compared to yesterday.",
                    delta > 0 ? "Warning" : "Success"));
            }
        }

        if (insights.Count < 2)
        {
            var peakHour = snapshot.HourlyActivity
                .Where(h => h.ActiveSeconds >= 60)
                .OrderByDescending(h => h.ActiveSeconds)
                .FirstOrDefault();

            if (peakHour is not null)
            {
                var startLabel = FormatHour(peakHour.Hour);
                var endLabel = FormatHour((peakHour.Hour + 1) % 24);
                insights.Add(new SmartInsightItem(
                    "Peak Activity Window",
                    $"Your busiest tracked period today was between {startLabel} and {endLabel} ({DurationFormatter.FormatCompact(peakHour.ActiveSeconds)} active).",
                    "Secondary"));
            }
        }

        if (insights.Count < 2 && snapshot.ProductiveSeconds + snapshot.EducationSeconds > 0)
        {
            var constructive = snapshot.ProductiveSeconds + snapshot.EducationSeconds;
            var pct = (double)constructive / snapshot.TotalActiveSeconds * 100.0;
            insights.Add(new SmartInsightItem(
                "Productive Share",
                $"{pct:0}% of today's active time ({DurationFormatter.FormatCompact(constructive)}) has been in Productive or Education apps.",
                "Success"));
        }

        return insights.Take(2).ToList();
    }

    private static string FormatHour(int hour)
    {
        var dt = new DateTime(2000, 1, 1, hour, 0, 0);
        return dt.ToString("h tt");
    }
}
