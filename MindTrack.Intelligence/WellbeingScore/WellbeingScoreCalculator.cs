using System.Globalization;
using MindTrack.Core.Models;

namespace MindTrack.Intelligence.WellbeingScore;

public static class WellbeingScoreCalculator
{
    public static WellbeingScoreRecord ComputeDailyScore(
        DateOnly date,
        long activeSeconds,
        long goalSeconds,
        long productiveSeconds,
        long distractingSeconds,
        long focusedSeconds,
        long focusGoalSeconds,
        int completedBreaks,
        int dismissedBreaks,
        long lateNightSeconds,
        WellbeingScoreRecord? yesterdayRecord = null)
    {
        if (activeSeconds <= 0)
        {
            return new WellbeingScoreRecord
            {
                LocalDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Score = 0,
                GoalAdherencePoints = 0,
                ProductivityPoints = 0,
                FocusPoints = 0,
                BreakPoints = 0,
                RoutinePoints = 0,
                Explanation = "No recorded screen activity yet today.",
                ComputedUtc = DateTimeOffset.UtcNow
            };
        }

        // 1. Goal Adherence (0-25): Full 25 when within goal; smoothly tapers down above goal.
        int goalPts;
        if (activeSeconds == 0)
        {
            goalPts = 25;
        }
        else if (goalSeconds <= 0 || activeSeconds <= goalSeconds)
        {
            goalPts = 25;
        }
        else
        {
            var overRatio = (double)(activeSeconds - goalSeconds) / goalSeconds;
            goalPts = Math.Clamp((int)Math.Round(25.0 * Math.Max(0.0, 1.0 - overRatio)), 0, 25);
        }

        // 2. Productive vs Distracting Balance (0-25)
        int prodPts;
        var categorizedTotal = productiveSeconds + distractingSeconds;
        if (activeSeconds < 60 || categorizedTotal == 0)
        {
            prodPts = 18; // Neutral baseline when insufficient categorized data
        }
        else
        {
            var prodShare = (double)productiveSeconds / categorizedTotal;
            prodPts = Math.Clamp((int)Math.Round(10.0 + (prodShare * 15.0)), 0, 25);
        }

        // 3. Focus Sessions (0-20)
        int focusPts;
        if (focusGoalSeconds <= 0 || focusedSeconds <= 0)
        {
            focusPts = activeSeconds < 1800 ? 10 : 4;
        }
        else
        {
            var focusRatio = Math.Clamp((double)focusedSeconds / focusGoalSeconds, 0.0, 1.0);
            focusPts = Math.Clamp((int)Math.Round(focusRatio * 20.0), 0, 20);
        }

        // 4. Break Consistency (0-15)
        int breakPts;
        if (activeSeconds < 1800)
        {
            breakPts = 15;
        }
        else
        {
            var totalBreakEvents = completedBreaks + dismissedBreaks;
            if (totalBreakEvents == 0)
                breakPts = 9;
            else
                breakPts = Math.Clamp((int)Math.Round(((double)completedBreaks / totalBreakEvents) * 15.0), 3, 15);
        }

        // 5. Late-Night & Routine Balance (0-15)
        int routinePts;
        if (lateNightSeconds <= 900) // <= 15 minutes
        {
            routinePts = 15;
        }
        else
        {
            var overMinutes = (lateNightSeconds - 900) / 60.0;
            routinePts = Math.Clamp((int)Math.Round(15.0 - (overMinutes / 8.0)), 0, 15);
        }

        var total = Math.Clamp(goalPts + prodPts + focusPts + breakPts + routinePts, 0, 100);
        var explanation = BuildExplanation(total, goalPts, prodPts, focusPts, breakPts, routinePts, yesterdayRecord);

        return new WellbeingScoreRecord
        {
            LocalDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Score = total,
            GoalAdherencePoints = goalPts,
            ProductivityPoints = prodPts,
            FocusPoints = focusPts,
            BreakPoints = breakPts,
            RoutinePoints = routinePts,
            Explanation = explanation,
            ComputedUtc = DateTimeOffset.UtcNow
        };
    }

    private static string BuildExplanation(
        int total,
        int goalPts,
        int prodPts,
        int focusPts,
        int breakPts,
        int routinePts,
        WellbeingScoreRecord? yesterday)
    {
        var notes = new List<string>();
        if (yesterday is not null)
        {
            var diff = total - yesterday.Score;
            if (diff >= 3)
                notes.Add($"Up {diff} points vs yesterday.");
            else if (diff <= -3)
                notes.Add($"Down {Math.Abs(diff)} points vs yesterday.");
            else
                notes.Add("Steady compared to yesterday.");
        }

        if (focusPts >= 16)
            notes.Add("Strong focus session progress.");
        else if (focusPts <= 6)
            notes.Add("Completing a focus session can lift today's score.");

        if (routinePts <= 8)
            notes.Add("Late-night screen time reduced routine balance.");
        else if (goalPts < 18)
            notes.Add("Daily screen-time goal was exceeded.");
        else if (prodPts >= 20)
            notes.Add("Healthy share of productive time.");

        if (breakPts >= 13 && notes.Count < 3)
            notes.Add("Consistent break habits.");

        return string.Join(" ", notes);
    }
}
