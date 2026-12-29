using System.Globalization;
using System.Text.RegularExpressions;

namespace MindTrack.Core.Services;

public enum LogSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// Thread-safe, privacy-sanitizing structured file logger with automatic size rotation.
/// Never throws to callers and avoids logging full URLs or sensitive personal inputs.
/// </summary>
public static partial class MindTrackLogger
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private static readonly object Sync = new();

    [GeneratedRegex(@"https?://[^\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UrlStripRegex();

    [GeneratedRegex(@"file://[^\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FileUriStripRegex();

    [GeneratedRegex(@"\b[A-Za-z]:[/\\]Users[/\\][^\\/\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UserProfilePathRegex();

    [GeneratedRegex(@"\\\\[^\\/\s""']+\\[^\\/\s""']+", RegexOptions.Compiled)]
    private static partial Regex UncPathRegex();

    [GeneratedRegex(@"(?i)(?:""(?<jk>password|passwd|secret|token|api[_-]?key|objective)""\s*:\s*""(?:[^""\\]|\\.)*""|\b(?<pk>password|passwd|secret|token|api[_-]?key|objective)\s*(?<sep>[:=])\s*(?:""(?:[^""\\]|\\.)*""|[^\s;,&""']+))")]
    private static partial Regex SecretPairRegex();

    [GeneratedRegex(@"(?i)\bbearer\s+[A-Za-z0-9\-._~+/]+=*")]
    private static partial Regex BearerTokenRegex();

    public static string LogDirectory
    {
        get
        {
            var envDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
            var baseDir = !string.IsNullOrWhiteSpace(envDir)
                ? envDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindTrack");
            return Path.Combine(baseDir, "logs");
        }
    }

    public static string CurrentLogFilePath => Path.Combine(LogDirectory, "mindtrack.log");

    public static void Info(string module, string category, string message)
        => Write(LogSeverity.Info, module, category, message);

    public static void Warning(string module, string category, string message, Exception? ex = null)
        => Write(LogSeverity.Warning, module, category, FormatWithException(message, ex));

    public static void Error(string module, string category, string message, Exception? ex = null)
        => Write(LogSeverity.Error, module, category, FormatWithException(message, ex));

    public static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return string.Empty;

        var singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var envDataDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir) && envDataDir.Length >= 4)
        {
            singleLine = singleLine.Replace(envDataDir, "[redacted-data-dir]", StringComparison.OrdinalIgnoreCase);
            singleLine = singleLine.Replace(envDataDir.Replace('\\', '/'), "[redacted-data-dir]", StringComparison.OrdinalIgnoreCase);
        }
        singleLine = UrlStripRegex().Replace(singleLine, "[redacted-url]");
        singleLine = FileUriStripRegex().Replace(singleLine, "[redacted-file-uri]");
        singleLine = UserProfilePathRegex().Replace(singleLine, @"[redacted-user-dir]");
        singleLine = UncPathRegex().Replace(singleLine, "[redacted-unc-path]");
        singleLine = SecretPairRegex().Replace(singleLine, m =>
            m.Groups["jk"].Success
                ? $"\"{m.Groups["jk"].Value}\":\"[redacted]\""
                : $"{m.Groups["pk"].Value}{m.Groups["sep"].Value}[redacted]");
        singleLine = BearerTokenRegex().Replace(singleLine, "Bearer [redacted]");
        return singleLine;
    }

    private static string FormatWithException(string message, Exception? ex)
    {
        var clean = SanitizeMessage(message);
        if (ex is null)
            return clean;

        return $"{clean} | {ex.GetType().Name}: {SanitizeMessage(ex.Message)}";
    }

    private static void Write(LogSeverity severity, string module, string category, string message)
    {
        try
        {
            var dir = LogDirectory;
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "mindtrack.log");
            var line = string.Create(CultureInfo.InvariantCulture,
                $"[{DateTimeOffset.Now:O}] [{severity}] [{module}] [{category}] {SanitizeMessage(message)}{Environment.NewLine}");

            lock (Sync)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxLogBytes)
                {
                    var archivePath = Path.Combine(dir, "mindtrack.1.log");
                    if (File.Exists(archivePath))
                        File.Delete(archivePath);
                    File.Move(logPath, archivePath);
                }

                File.AppendAllText(logPath, line);
            }
        }
        catch
        {
            // Logging must never crash host workflows.
        }
    }
}
