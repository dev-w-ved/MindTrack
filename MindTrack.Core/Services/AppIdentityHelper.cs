using System.Security;

namespace MindTrack.Core.Services;

/// <summary>
/// Normalizes Windows executable names and paths and derives collision-free application identity keys.
/// Preserves case-insensitive Windows path semantics and safe fallbacks when full paths are unavailable.
/// </summary>
public static class AppIdentityHelper
{
    public const string UnknownExecutableName = "unknown.exe";

    public static string NormalizeExecutableName(string? executableName, string? normalizedPath = null)
    {
        var candidate = TrimQuotesAndWhitespace(executableName);
        if (!string.IsNullOrEmpty(candidate) && !HasControlOrInvalidFileChars(candidate))
        {
            try
            {
                var fileName = Path.GetFileName(candidate);
                if (!string.IsNullOrWhiteSpace(fileName))
                    return fileName.Trim().ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                // Fall through to path or safe fallback.
            }
        }

        if (!string.IsNullOrWhiteSpace(normalizedPath))
        {
            try
            {
                var fromPath = Path.GetFileName(normalizedPath);
                if (!string.IsNullOrWhiteSpace(fromPath))
                    return fromPath.Trim().ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                // Fall through.
            }
        }

        var fallback = TrimQuotesAndWhitespace(candidate);
        if (!string.IsNullOrEmpty(fallback))
        {
            var sanitized = new string(fallback
                .Where(c => !char.IsControl(c) && c != '\\' && c != '/' && c != ':' && c != '*' && c != '?' && c != '"' && c != '<' && c != '>' && c != '|')
                .ToArray())
                .Trim()
                .ToLowerInvariant();
            if (!string.IsNullOrEmpty(sanitized))
                return sanitized;
        }

        return UnknownExecutableName;
    }

    public static string? NormalizeExecutablePath(string? executablePath)
    {
        var candidate = TrimQuotesAndWhitespace(executablePath);
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        // Strip Win32 extended/NT path prefixes before validating '?' characters inside the path body.
        if (candidate.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            candidate = @"\\" + candidate[8..];
        }
        else if (candidate.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            candidate = @"\\" + candidate[8..];
        }
        else if (candidate.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
                 candidate.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[4..];
        }

        if (HasControlOrInvalidPathChars(candidate))
            return null;

        candidate = candidate.Replace('/', '\\');

        // Reject colons outside standard Windows drive specifier "X:\" (e.g. NTFS ADS or malformed schemes like "foo:bar").
        var colonIndex = candidate.IndexOf(':');
        if (colonIndex >= 0)
        {
            if (colonIndex != 1 || candidate.Length < 3 || !char.IsLetter(candidate[0]) || candidate[2] != '\\')
                return null;
            if (candidate.IndexOf(':', 2) >= 0)
                return null;
        }

        if (!Path.IsPathFullyQualified(candidate))
            return null;

        try
        {
            var fullPath = Path.GetFullPath(candidate).TrimEnd('\\');
            var fileName = Path.GetFileName(fullPath);
            if (string.IsNullOrWhiteSpace(fileName))
                return null;

            return fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return null;
        }
    }

    public static string? NormalizePackageFamilyName(string? packageFamilyName)
    {
        var trimmed = TrimQuotesAndWhitespace(packageFamilyName);
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch == '|' || ch == '\\' || ch == '/')
                return null;
        }

        return trimmed.ToLowerInvariant();
    }

    public static string ComputeIdentityKey(
        string? executableName,
        string? executablePath,
        string? packageFamilyName = null)
    {
        var normalizedPath = NormalizeExecutablePath(executablePath);
        var normalizedExe = NormalizeExecutableName(executableName, normalizedPath);
        var normalizedPfn = NormalizePackageFamilyName(packageFamilyName);

        if (!string.IsNullOrEmpty(normalizedPfn))
            return $"pkg:{normalizedPfn}|{normalizedExe}";

        if (!string.IsNullOrEmpty(normalizedPath))
            return $"path:{normalizedPath.ToLowerInvariant()}";

        return $"name:{normalizedExe}";
    }

    private static string TrimQuotesAndWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return value.Trim().Trim('"').Trim();
    }

    private static bool HasControlOrInvalidFileChars(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
            if (Array.IndexOf(invalid, ch) >= 0)
                return true;
        }
        return false;
    }

    private static bool HasControlOrInvalidPathChars(string value)
    {
        var invalid = Path.GetInvalidPathChars();
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
            if (Array.IndexOf(invalid, ch) >= 0)
                return true;
            if (ch is '*' or '?' or '"' or '<' or '>' or '|')
                return true;
        }
        return false;
    }
}
