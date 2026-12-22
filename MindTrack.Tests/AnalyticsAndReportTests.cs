using System.Text;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence.Analytics;
using Xunit;

namespace MindTrack.Tests;

public sealed class AnalyticsAndReportTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly UsageAnalyticsService _analytics;

    public AnalyticsAndReportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackM2Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var options = new DatabaseOptions(Path.Combine(_tempDir, "m2.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        _usageRepo = new SqliteUsageRepository(factory);
        _analytics = new UsageAnalyticsService(_usageRepo);
    }

    [Fact]
    public async Task BuildReportAndHistory_AggregatesMultiDayUsageAccurately()
    {
        await _usageRepo.InitializeAsync();
        var day1 = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        var day3 = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);

        var code = await _usageRepo.UpsertApplicationAsync("code.exe", "Visual Studio Code", null, AppCategory.Productive, day1);
        var spotify = await _usageRepo.UpsertApplicationAsync("spotify.exe", "Spotify", null, AppCategory.Entertainment, day3);

        await _usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = "g1",
                AppId = code.Id,
                StartUtc = day1,
                EndUtc = day1.AddMinutes(30),
                LocalDate = "2026-12-19",
                LocalHour = 10,
                ActiveSeconds = 1800,
                IdleSeconds = 120,
                EndReason = SessionEndReason.AppSwitched
            },
            new UsageSession
            {
                SessionGroupId = "g2",
                AppId = code.Id,
                StartUtc = day3,
                EndUtc = day3.AddMinutes(45),
                LocalDate = "2026-12-21",
                LocalHour = 14,
                ActiveSeconds = 2700,
                IdleSeconds = 60,
                EndReason = SessionEndReason.AppSwitched
            },
            new UsageSession
            {
                SessionGroupId = "g3",
                AppId = spotify.Id,
                StartUtc = day3.AddHours(1),
                EndUtc = day3.AddHours(1).AddMinutes(15),
                LocalDate = "2026-12-21",
                LocalHour = 15,
                ActiveSeconds = 900,
                IdleSeconds = 0,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var from = new DateOnly(2026, 12, 19);
        var to = new DateOnly(2026, 12, 21);
        var report = await _analytics.BuildReportAsync(from, to);

        Assert.Equal(3, report.DayCount);
        Assert.Equal(5400, report.TotalActiveSeconds);
        Assert.Equal(180, report.TotalIdleSeconds);
        Assert.Equal(1800, report.DailyAverageActiveSeconds);
        Assert.Equal(4500, report.ProductiveSeconds);
        Assert.Equal(900, report.UnproductiveSeconds);
        Assert.Equal(3, report.TotalSessions);
        Assert.Equal(3, report.DailyTrend.Count);
        Assert.Equal(0, report.DailyTrend[1].ActiveSeconds); // 2026-12-20 empty day preserved
        Assert.Equal(2, report.Applications.Count);
        Assert.Equal("Visual Studio Code", report.Applications[0].DisplayName);

        var history = await _analytics.BuildApplicationHistoryAsync(code, to, historyDays: 14);
        Assert.Equal(2700, history.TodayActiveSeconds);
        Assert.Equal(4500, history.WeekActiveSeconds);
        Assert.Equal(4500, history.MonthActiveSeconds);
        Assert.Equal(2250, history.DailyAverageSeconds); // 4500 / 2 active days
        Assert.Equal(2, history.MonthLaunches);
        Assert.Equal(2700, history.LongestSessionSeconds);
        Assert.Equal(14, history.DailyHistory.Count);
    }

    [Fact]
    public async Task ReportExporter_WritesValidCsvAndMultiPagePdf()
    {
        var apps = Enumerable.Range(1, 50)
            .Select(i => new AppAnalyticsSummary(
                i,
                $"app{i}.exe",
                $"App \"Name\" #{i}",
                null,
                i % 2 == 0 ? AppCategory.Productive : AppCategory.Entertainment,
                i * 120L,
                10L,
                i,
                i * 60,
                2.0))
            .ToList();

        var report = new AnalyticsReport
        {
            FromDate = new DateOnly(2026, 12, 15),
            ToDate = new DateOnly(2026, 12, 21),
            DayCount = 7,
            TotalActiveSeconds = 12000,
            TotalIdleSeconds = 600,
            ProductiveSeconds = 8000,
            UnproductiveSeconds = 4000,
            TotalSessions = 25,
            FocusSummary = new FocusSummarySnapshot(2, 3000, 1, 5400),
            DailyTrend =
            [
                new DailyTrendPoint(new DateOnly(2026, 12, 15), 2000, 100, 1500, 500),
                new DailyTrendPoint(new DateOnly(2026, 12, 21), 10000, 500, 6500, 3500)
            ],
            CategoryBreakdown =
            [
                new CategoryUsageBreakdown(AppCategory.Productive, 8000, 66.7),
                new CategoryUsageBreakdown(AppCategory.Entertainment, 4000, 33.3)
            ],
            Applications = apps
        };

        var csvPath = Path.Combine(_tempDir, "report.csv");
        await ReportExporter.ExportCsvAsync(report, csvPath);
        var csv = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("DateRange,2026-12-15,2026-12-21", csv);
        Assert.Contains("\"App \"\"Name\"\" #1\"", csv);

        var pdfPath = Path.Combine(_tempDir, "report.pdf");
        ReportExporter.ExportPdf(report, pdfPath);
        var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
        var pdfText = Encoding.Latin1.GetString(pdfBytes);

        Assert.StartsWith("%PDF-1.4", pdfText);
        Assert.Contains("MindTrack Digital Wellbeing Report", pdfText);
        Assert.Contains("xref", pdfText);
        Assert.Contains("startxref", pdfText);
        Assert.EndsWith("%%EOF\n", pdfText);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup lock.
        }
    }
}
