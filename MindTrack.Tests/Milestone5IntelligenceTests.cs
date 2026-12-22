using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence.Analytics;
using MindTrack.Intelligence.Predictions;
using MindTrack.Intelligence.WellbeingScore;
using Xunit;

namespace MindTrack.Tests;

public sealed class Milestone5IntelligenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly SqliteWebsiteRepository _websiteRepo;
    private readonly SqliteSettingsRepository _settingsRepo;
    private readonly SqliteWellbeingRepository _wellbeingRepo;

    public Milestone5IntelligenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackM5Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var options = new DatabaseOptions(Path.Combine(_tempDir, "m5.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        _usageRepo = new SqliteUsageRepository(factory);
        _websiteRepo = new SqliteWebsiteRepository(factory);
        _settingsRepo = new SqliteSettingsRepository(factory);
        _wellbeingRepo = new SqliteWellbeingRepository(factory);
    }

    [Fact]
    public void WellbeingScoreCalculator_ComputesTransparentFactorsAndExplanation()
    {
        var today = new DateOnly(2026, 12, 21);
        var yesterday = new WellbeingScoreRecord { LocalDate = "2026-12-20", Score = 72 };

        var high = WellbeingScoreCalculator.ComputeDailyScore(
            today,
            activeSeconds: 4 * 3600,
            goalSeconds: 6 * 3600,
            productiveSeconds: 3 * 3600,
            distractingSeconds: 3600,
            focusedSeconds: 5400,
            focusGoalSeconds: 5400,
            completedBreaks: 4,
            dismissedBreaks: 0,
            lateNightSeconds: 0,
            yesterdayRecord: yesterday);

        Assert.InRange(high.Score, 90, 100);
        Assert.Equal(25, high.GoalAdherencePoints);
        Assert.Equal(20, high.FocusPoints);
        Assert.Equal(15, high.RoutinePoints);
        Assert.Contains("Up", high.Explanation);

        var overloaded = WellbeingScoreCalculator.ComputeDailyScore(
            today,
            activeSeconds: 10 * 3600,
            goalSeconds: 6 * 3600,
            productiveSeconds: 1800,
            distractingSeconds: 8 * 3600,
            focusedSeconds: 0,
            focusGoalSeconds: 5400,
            completedBreaks: 0,
            dismissedBreaks: 4,
            lateNightSeconds: 5400);

        Assert.True(overloaded.Score < 50);
    }

    [Fact]
    public void PredictiveAnalytics_RequiresBaselineBeforeForecasting()
    {
        var service = new PredictiveAnalyticsService();
        var today = new DateOnly(2026, 12, 21);

        // Only 2 prior days -> insufficient
        var twoDays = new List<DailyUsageSummary>
        {
            new() { LocalDate = "2026-12-19", TotalActiveSeconds = 7200 },
            new() { LocalDate = "2026-12-20", TotalActiveSeconds = 8000 }
        };
        var insufficient = service.BuildForecast(today, 3600, twoDays, 6 * 3600);
        Assert.False(insufficient.HasSufficientData);

        // 4 prior days -> valid forecast
        var fourDays = new List<DailyUsageSummary>
        {
            new() { LocalDate = "2026-12-17", TotalActiveSeconds = 7200 },
            new() { LocalDate = "2026-12-18", TotalActiveSeconds = 9000 },
            new() { LocalDate = "2026-12-19", TotalActiveSeconds = 10800 },
            new() { LocalDate = "2026-12-20", TotalActiveSeconds = 12600 }
        };
        var forecast = service.BuildForecast(today, 5400, fourDays, 6 * 3600);
        Assert.True(forecast.HasSufficientData);
        Assert.True(forecast.ExpectedDailyActiveSeconds >= 5400);
        Assert.InRange(forecast.ExceedDailyGoalProbabilityPercent, 1, 100);
    }

    [Fact]
    public void RoutineWindow_IdentifiesLateNightCorrectly()
    {
        var bedtime = new TimeOnly(23, 0);
        var wake = new TimeOnly(7, 0);

        Assert.True(InsightsHubOrchestrator.IsOutsidePreferredHours(new TimeOnly(23, 30), bedtime, wake));
        Assert.True(InsightsHubOrchestrator.IsOutsidePreferredHours(new TimeOnly(1, 15), bedtime, wake));
        Assert.False(InsightsHubOrchestrator.IsOutsidePreferredHours(new TimeOnly(14, 0), bedtime, wake));
    }

    [Fact]
    public async Task OrchestratorAndGamification_UnlockAchievementsAndPersistWellbeingScore()
    {
        await _usageRepo.InitializeAsync();
        var today = new DateOnly(2026, 12, 21);

        await _wellbeingRepo.SaveFocusSessionAsync(new FocusSessionRecord
        {
            LocalDate = today.ToString("yyyy-MM-dd"),
            StartUtc = DateTimeOffset.UtcNow.AddMinutes(-30),
            EndUtc = DateTimeOffset.UtcNow,
            PlannedSeconds = 1500,
            CompletedSeconds = 1500,
            Objective = "Test",
            Status = FocusSessionStatus.Completed
        });

        var gamification = new GamificationService(_wellbeingRepo, _usageRepo, _wellbeingRepo);
        var orchestrator = new InsightsHubOrchestrator(
            _usageRepo,
            _websiteRepo,
            _settingsRepo,
            _wellbeingRepo,
            gamification,
            new PredictiveAnalyticsService());

        var snapshot = new DashboardSnapshot
        {
            Date = today,
            TotalActiveSeconds = 3600,
            ProductiveSeconds = 2800,
            FocusSummary = new FocusSummarySnapshot(1, 1500, 1, 5400),
            HourlyActivity = Enumerable.Range(0, 24).Select(h => new HourlyActivityPoint(h, h == 10 ? 3600 : 0, 0)).ToArray(),
            TopApplications = [new TopAppUsageItem(1, "code.exe", "Visual Studio Code", null, AppCategory.Productive, 2800, 77.8, 0, false)]
        };

        var hub = await orchestrator.BuildHubReportAsync(today, snapshot);
        Assert.InRange(hub.Wellbeing.Today.Score, 1, 100);
        Assert.Contains(hub.Achievements, a => a.Key == "first_focus" && a.IsUnlocked);

        var persistedScores = await _wellbeingRepo.GetWellbeingScoreHistoryAsync(today, today);
        Assert.Single(persistedScores);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }
}
