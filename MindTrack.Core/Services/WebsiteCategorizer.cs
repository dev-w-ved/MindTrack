using System.Globalization;
using MindTrack.Core.Models;

namespace MindTrack.Core.Services;

public static class WebsiteCategorizer
{
    private static readonly Dictionary<string, AppCategory> KnownDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        // Productive
        ["github.com"] = AppCategory.Productive,
        ["gitlab.com"] = AppCategory.Productive,
        ["bitbucket.org"] = AppCategory.Productive,
        ["stackoverflow.com"] = AppCategory.Productive,
        ["stackexchange.com"] = AppCategory.Productive,
        ["learn.microsoft.com"] = AppCategory.Productive,
        ["docs.microsoft.com"] = AppCategory.Productive,
        ["developer.mozilla.org"] = AppCategory.Productive,
        ["notion.so"] = AppCategory.Productive,
        ["figma.com"] = AppCategory.Productive,
        ["linear.app"] = AppCategory.Productive,
        ["vercel.com"] = AppCategory.Productive,
        ["jira.atlassian.com"] = AppCategory.Productive,
        ["docs.google.com"] = AppCategory.Productive,
        ["sheets.google.com"] = AppCategory.Productive,
        ["drive.google.com"] = AppCategory.Productive,
        ["chatgpt.com"] = AppCategory.Productive,
        ["claude.ai"] = AppCategory.Productive,

        // Education
        ["coursera.org"] = AppCategory.Education,
        ["udemy.com"] = AppCategory.Education,
        ["edx.org"] = AppCategory.Education,
        ["khanacademy.org"] = AppCategory.Education,
        ["wikipedia.org"] = AppCategory.Education,
        ["arxiv.org"] = AppCategory.Education,
        ["leetcode.com"] = AppCategory.Education,

        // Communication
        ["mail.google.com"] = AppCategory.Communication,
        ["outlook.live.com"] = AppCategory.Communication,
        ["outlook.office.com"] = AppCategory.Communication,
        ["slack.com"] = AppCategory.Communication,
        ["teams.microsoft.com"] = AppCategory.Communication,
        ["meet.google.com"] = AppCategory.Communication,
        ["zoom.us"] = AppCategory.Communication,
        ["web.whatsapp.com"] = AppCategory.Communication,

        // Social
        ["instagram.com"] = AppCategory.Social,
        ["facebook.com"] = AppCategory.Social,
        ["x.com"] = AppCategory.Social,
        ["twitter.com"] = AppCategory.Social,
        ["reddit.com"] = AppCategory.Social,
        ["linkedin.com"] = AppCategory.Social,
        ["tiktok.com"] = AppCategory.Social,
        ["threads.net"] = AppCategory.Social,
        ["discord.com"] = AppCategory.Social,

        // Entertainment
        ["youtube.com"] = AppCategory.Entertainment,
        ["netflix.com"] = AppCategory.Entertainment,
        ["twitch.tv"] = AppCategory.Entertainment,
        ["spotify.com"] = AppCategory.Entertainment,
        ["primevideo.com"] = AppCategory.Entertainment,
        ["disneyplus.com"] = AppCategory.Entertainment,
        ["hulu.com"] = AppCategory.Entertainment,
        ["soundcloud.com"] = AppCategory.Entertainment
    };

    private static readonly IdnMapping IdnMapper = new();

    public static string NormalizeDomain(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.IdnHost))
        {
            trimmed = uri.IdnHost.ToLowerInvariant();
        }
        else
        {
            trimmed = trimmed.ToLowerInvariant();

            // Strip any scheme prefix, userinfo credentials (user:pass@), paths, queries, fragments, and ports.
            var schemeIdx = trimmed.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx >= 0)
                trimmed = trimmed[(schemeIdx + 3)..];

            var slashIdx = trimmed.IndexOfAny(['/', '?', '#']);
            if (slashIdx >= 0)
                trimmed = trimmed[..slashIdx];

            var atIdx = trimmed.LastIndexOf('@');
            if (atIdx >= 0 && atIdx < trimmed.Length - 1)
                trimmed = trimmed[(atIdx + 1)..];
            else if (atIdx >= 0)
                return string.Empty;

            var colonIdx = trimmed.IndexOf(':');
            if (colonIdx >= 0)
                trimmed = trimmed[..colonIdx];

            if (trimmed.Any(static c => c > 0x7F))
            {
                try
                {
                    trimmed = IdnMapper.GetAscii(trimmed).ToLowerInvariant();
                }
                catch (ArgumentException)
                {
                    return string.Empty;
                }
            }
        }

        if (trimmed.StartsWith("www.", StringComparison.Ordinal))
            trimmed = trimmed[4..];

        trimmed = trimmed.TrimEnd('.');
        if (trimmed.Length == 0 || trimmed.Length > 255)
            return string.Empty;

        if (trimmed.StartsWith('-') || trimmed.EndsWith('-') || trimmed.Contains("..", StringComparison.Ordinal))
            return string.Empty;

        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '.' || ch == '-'))
                return string.Empty;
        }

        if (!trimmed.Contains('.'))
            return string.Empty;

        var labels = trimmed.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-'))
                return string.Empty;
        }

        return trimmed;
    }

    public static AppCategory GetDefaultCategory(string domain)
    {
        var normalized = NormalizeDomain(domain);
        if (string.IsNullOrEmpty(normalized))
            return AppCategory.Neutral;

        if (KnownDomains.TryGetValue(normalized, out var cat))
            return cat;

        // Check parent domain fallback (e.g. en.wikipedia.org -> wikipedia.org)
        var dotIdx = normalized.IndexOf('.');
        while (dotIdx > 0 && dotIdx < normalized.Length - 1)
        {
            var parent = normalized[(dotIdx + 1)..];
            if (KnownDomains.TryGetValue(parent, out var parentCat))
                return parentCat;
            dotIdx = normalized.IndexOf('.', dotIdx + 1);
        }

        return AppCategory.Neutral;
    }
}
