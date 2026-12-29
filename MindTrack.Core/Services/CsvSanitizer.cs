namespace MindTrack.Core.Services;

/// <summary>
/// Formats CSV cells with RFC 4180 quoting and spreadsheet formula-injection neutralization.
/// </summary>
public static class CsvSanitizer
{
    public static string EscapeCell(string? value)
    {
        var raw = value ?? string.Empty;
        if (NeedsFormulaNeutralization(raw))
        {
            raw = "'" + raw;
        }

        return $"\"{raw.Replace("\"", "\"\"")}\"";
    }

    private static bool NeedsFormulaNeutralization(string value)
    {
        if (value.Length == 0)
            return false;

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
            return true;

        var trimmed = value.TrimStart();
        return trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@';
    }
}
