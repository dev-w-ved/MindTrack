using System.Globalization;
using System.Text;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Intelligence.Analytics;

public static class ReportExporter
{
    public static async Task ExportCsvAsync(AnalyticsReport report, string filePath, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("TYME Usage Report");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"DateRange,{report.FromDate:yyyy-MM-dd},{report.ToDate:yyyy-MM-dd}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"TotalActiveSeconds,{report.TotalActiveSeconds}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"TotalIdleSeconds,{report.TotalIdleSeconds}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"ProductiveSeconds,{report.ProductiveSeconds}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"UnproductiveSeconds,{report.UnproductiveSeconds}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"NeutralSeconds,{report.NeutralSeconds}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"DailyAverageActiveSeconds,{report.DailyAverageActiveSeconds}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"TotalSessions,{report.TotalSessions}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"FocusSessionsCompleted,{report.FocusSummary.CompletedSessions}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"FocusedSeconds,{report.FocusSummary.TotalFocusedSeconds}"));
        sb.AppendLine();

        sb.AppendLine("Daily Trend");
        sb.AppendLine("Date,ActiveSeconds,IdleSeconds,ProductiveSeconds,UnproductiveSeconds");
        foreach (var day in report.DailyTrend)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{day.Date:yyyy-MM-dd},{day.ActiveSeconds},{day.IdleSeconds},{day.ProductiveSeconds},{day.UnproductiveSeconds}"));
        }

        sb.AppendLine();
        sb.AppendLine("Application Breakdown");
        sb.AppendLine("Application,Executable,Category,ActiveSeconds,IdleSeconds,SharePercent,Sessions,LongestSessionSeconds");
        foreach (var app in report.Applications)
        {
            var safeName = EscapeCsv(app.DisplayName);
            var safeExe = EscapeCsv(app.ExecutableName);
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{safeName},{safeExe},{app.Category},{app.ActiveSeconds},{app.IdleSeconds},{app.PercentageOfTotal:0.0},{app.SessionCount},{app.LongestSessionSeconds}"));
        }

        await WriteFileAtomicallyAsync(filePath, Encoding.UTF8.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
    }

    private static async Task WriteFileAtomicallyAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(dir))
            dir = ".";
        Directory.CreateDirectory(dir);
        var tmpPath = Path.Combine(dir, $".export-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    public static void ExportPdf(AnalyticsReport report, string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var writer = new SimplePdfReportWriter();
        writer.AddTitle("TYME Digital Wellbeing Report");
        writer.AddSubtitle($"Period: {report.FromDate:yyyy-MM-dd} to {report.ToDate:yyyy-MM-dd}  ({report.DayCount} day(s))");
        writer.AddDivider();

        writer.AddSectionHeading("SUMMARY");
        writer.AddKeyValue("Total Active Screen Time", DurationFormatter.FormatCompact(report.TotalActiveSeconds));
        writer.AddKeyValue("Daily Average Active Time", DurationFormatter.FormatCompact(report.DailyAverageActiveSeconds));
        writer.AddKeyValue("Total Idle Time", DurationFormatter.FormatCompact(report.TotalIdleSeconds));
        writer.AddKeyValue("Productive / Education", DurationFormatter.FormatCompact(report.ProductiveSeconds));
        writer.AddKeyValue("Entertainment / Social / Gaming", DurationFormatter.FormatCompact(report.UnproductiveSeconds));
        writer.AddKeyValue("Total Recorded Sessions", report.TotalSessions.ToString(CultureInfo.InvariantCulture));
        writer.AddKeyValue("Completed Focus Sessions", $"{report.FocusSummary.CompletedSessions} ({DurationFormatter.FormatCompact(report.FocusSummary.TotalFocusedSeconds)})");
        writer.AddSpacer(10);

        writer.AddSectionHeading("CATEGORY BREAKDOWN");
        if (report.CategoryBreakdown.Count == 0)
        {
            writer.AddBodyLine("No categorized application activity recorded in this period.");
        }
        else
        {
            foreach (var cat in report.CategoryBreakdown)
            {
                writer.AddKeyValue(cat.Category.ToString(), $"{DurationFormatter.FormatCompact(cat.ActiveSeconds)} ({cat.Percentage:0.0}%)");
            }
        }
        writer.AddSpacer(10);

        writer.AddSectionHeading("DAILY TREND");
        foreach (var day in report.DailyTrend)
        {
            if (day.ActiveSeconds == 0 && report.DailyTrend.Count > 14)
                continue;

            writer.AddKeyValue(
                day.Date.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture),
                $"Active: {DurationFormatter.FormatCompact(day.ActiveSeconds)}   |   Idle: {DurationFormatter.FormatCompact(day.IdleSeconds)}");
        }
        writer.AddSpacer(10);

        writer.AddSectionHeading("TOP APPLICATIONS");
        if (report.Applications.Count == 0)
        {
            writer.AddBodyLine("No application activity recorded in this period.");
        }
        else
        {
            foreach (var app in report.Applications.Take(40))
            {
                writer.AddKeyValue(
                    $"{app.DisplayName} [{app.Category}]",
                    $"{DurationFormatter.FormatCompact(app.ActiveSeconds)} ({app.PercentageOfTotal:0.0}%) - {app.SessionCount} sessions");
            }
        }

        writer.Save(filePath);
    }

    private static string EscapeCsv(string value) =>
        CsvSanitizer.EscapeCell(value);

    /// <summary>
    /// Minimal dependency-free PDF 1.4 generator with standard Helvetica Type1 fonts and accurate xref offsets.
    /// </summary>
    private sealed class SimplePdfReportWriter
    {
        private const double PageWidth = 595.0;  // A4 width (pt)
        private const double PageHeight = 842.0; // A4 height (pt)
        private const double MarginX = 48.0;
        private const double TopY = 792.0;
        private const double BottomY = 52.0;

        private readonly List<StringBuilder> _pages = [new StringBuilder()];
        private double _cursorY = TopY;

        public void AddTitle(string text)
        {
            EnsureSpace(26);
            DrawText(text, MarginX, _cursorY, 18, bold: true, 0.08, 0.09, 0.11);
            _cursorY -= 24;
        }

        public void AddSubtitle(string text)
        {
            EnsureSpace(18);
            DrawText(text, MarginX, _cursorY, 10.5, bold: false, 0.36, 0.38, 0.44);
            _cursorY -= 16;
        }

        public void AddDivider()
        {
            EnsureSpace(14);
            CurrentStream().AppendFormat(CultureInfo.InvariantCulture,
                "0.43 0.36 0.91 RG 1.2 w {0:0.##} {1:0.##} m {2:0.##} {1:0.##} l S\n",
                MarginX, _cursorY, PageWidth - MarginX);
            _cursorY -= 16;
        }

        public void AddSectionHeading(string text)
        {
            EnsureSpace(20);
            DrawText(text, MarginX, _cursorY, 10, bold: true, 0.43, 0.36, 0.91);
            _cursorY -= 16;
        }

        public void AddKeyValue(string key, string value)
        {
            EnsureSpace(15);
            DrawText(Truncate(key, 38), MarginX, _cursorY, 10, bold: false, 0.12, 0.13, 0.16);
            DrawText(Truncate(value, 44), 306, _cursorY, 10, bold: true, 0.12, 0.13, 0.16);
            _cursorY -= 15;
        }

        public void AddBodyLine(string text)
        {
            EnsureSpace(15);
            DrawText(Truncate(text, 90), MarginX, _cursorY, 10, bold: false, 0.25, 0.27, 0.32);
            _cursorY -= 15;
        }

        public void AddSpacer(double pts) => _cursorY -= pts;

        public void Save(string filePath)
        {
            // Object numbering:
            // 1: Catalog
            // 2: Pages
            // 3: Font F1 (Helvetica)
            // 4: Font F2 (Helvetica-Bold)
            // 5..(4 + 2*N): Page & Content stream pairs
            var pageCount = _pages.Count;
            var objects = new List<byte[]>
            {
                AsciiBytes("<< /Type /Catalog /Pages 2 0 R >>"),
                AsciiBytes(BuildPagesObject(pageCount)),
                AsciiBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
                AsciiBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>")
            };

            for (var i = 0; i < pageCount; i++)
            {
                var pageObjNum = 5 + (i * 2);
                var contentObjNum = pageObjNum + 1;
                objects.Add(AsciiBytes(
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth:0} {PageHeight:0}] " +
                    $"/Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentObjNum} 0 R >>"));

                var streamContent = _pages[i].ToString();
                var streamBytes = Encoding.Latin1.GetBytes(streamContent);
                var header = AsciiBytes($"<< /Length {streamBytes.Length} >>\nstream\n");
                var footer = AsciiBytes("\nendstream");

                var combined = new byte[header.Length + streamBytes.Length + footer.Length];
                Buffer.BlockCopy(header, 0, combined, 0, header.Length);
                Buffer.BlockCopy(streamBytes, 0, combined, header.Length, streamBytes.Length);
                Buffer.BlockCopy(footer, 0, combined, header.Length + streamBytes.Length, footer.Length);
                objects.Add(combined);
            }

            using var ms = new MemoryStream();
            WriteAscii(ms, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

            var offsets = new List<long>(objects.Count + 1) { 0 };
            for (var i = 0; i < objects.Count; i++)
            {
                offsets.Add(ms.Position);
                WriteAscii(ms, $"{i + 1} 0 obj\n");
                ms.Write(objects[i], 0, objects[i].Length);
                WriteAscii(ms, "\nendobj\n");
            }

            var xrefOffset = ms.Position;
            WriteAscii(ms, $"xref\n0 {objects.Count + 1}\n");
            WriteAscii(ms, "0000000000 65535 f \n");
            for (var i = 1; i <= objects.Count; i++)
            {
                WriteAscii(ms, $"{offsets[i]:D10} 00000 n \n");
            }

            WriteAscii(ms,
                $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");

            var dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(dir))
                dir = ".";
            Directory.CreateDirectory(dir);
            var tmpPath = Path.Combine(dir, $".pdf-export-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(tmpPath, ms.ToArray());
                File.Move(tmpPath, filePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }

        private void EnsureSpace(double needed)
        {
            if (_cursorY - needed >= BottomY)
                return;

            _pages.Add(new StringBuilder());
            _cursorY = TopY;
        }

        private StringBuilder CurrentStream() => _pages[^1];

        private void DrawText(string text, double x, double y, double size, bool bold, double r, double g, double b)
        {
            var font = bold ? "/F2" : "/F1";
            var escaped = EscapePdfText(text);
            CurrentStream().AppendFormat(CultureInfo.InvariantCulture,
                "BT {0} {1:0.##} Tf {2:0.##} {3:0.##} {4:0.##} rg 1 0 0 1 {5:0.##} {6:0.##} Tm ({7}) Tj ET\n",
                font, size, r, g, b, x, y, escaped);
        }

        private static string BuildPagesObject(int pageCount)
        {
            var kids = string.Join(" ", Enumerable.Range(0, pageCount).Select(i => $"{5 + i * 2} 0 R"));
            return $"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>";
        }

        private static string EscapePdfText(string input)
        {
            var sb = new StringBuilder(input.Length);
            foreach (var ch in input)
            {
                switch (ch)
                {
                    case '\u2013':
                    case '\u2212':
                        sb.Append('-');
                        continue;
                    case '\u2014':
                        sb.Append("--");
                        continue;
                    case '\u2018':
                    case '\u2019':
                        sb.Append('\'');
                        continue;
                    case '\u201C':
                    case '\u201D':
                        sb.Append('"');
                        continue;
                    case '\u2022':
                        sb.Append('*');
                        continue;
                    case '\u2026':
                        sb.Append("...");
                        continue;
                }

                // WinAnsiEncoding skips C1 control codepoints (127..159) except custom glyphs; map non-printable safely.
                var safe = (ch >= 32 && ch <= 126) || (ch >= 160 && ch <= 255) ? ch : '?';
                switch (safe)
                {
                    case '\\': sb.Append(@"\\"); break;
                    case '(': sb.Append(@"\("); break;
                    case ')': sb.Append(@"\)"); break;
                    default: sb.Append(safe); break;
                }
            }
            return sb.ToString();
        }

        private static string Truncate(string s, int max) =>
            s.Length <= max ? s : s[..(max - 3)] + "...";

        private static byte[] AsciiBytes(string s) => Encoding.Latin1.GetBytes(s);
        private static void WriteAscii(Stream s, string str)
        {
            var bytes = Encoding.Latin1.GetBytes(str);
            s.Write(bytes, 0, bytes.Length);
        }
    }
}
