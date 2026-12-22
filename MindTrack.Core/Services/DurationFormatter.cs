namespace MindTrack.Core.Services;

public static class DurationFormatter
{
    public static string FormatCompact(long totalSeconds)
    {
        if (totalSeconds <= 0)
            return "0m";

        if (totalSeconds < 60)
            return $"{totalSeconds}s";

        var totalMinutes = totalSeconds / 60;
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours == 0)
            return $"{minutes}m";

        return minutes == 0 ? $"{hours}h" : $"{hours}h {minutes}m";
    }

    public static string FormatDetailed(long totalSeconds)
    {
        if (totalSeconds <= 0)
            return "0s";

        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        if (hours > 0)
            return $"{hours}h {minutes:D2}m";

        if (minutes > 0)
            return $"{minutes}m {seconds:D2}s";

        return $"{seconds}s";
    }

    public static string FormatDelta(long deltaSeconds)
    {
        if (deltaSeconds == 0)
            return "Same as yesterday";

        var prefix = deltaSeconds > 0 ? "+" : "-";
        return $"{prefix}{FormatCompact(Math.Abs(deltaSeconds))} vs yesterday";
    }
}
