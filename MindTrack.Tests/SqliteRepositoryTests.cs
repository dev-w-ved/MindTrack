using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using Xunit;

namespace MindTrack.Tests;

public sealed class SqliteRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DatabaseOptions _options;
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly SqliteSettingsRepository _settingsRepo;

    public SqliteRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _options = new DatabaseOptions(
            Path.Combine(_tempDir, "test.db"),
            Path.Combine(_tempDir, "backups"));
        _factory = new SqliteConnectionFactory(_options);
        _usageRepo = new SqliteUsageRepository(_factory);
        _settingsRepo = new SqliteSettingsRepository(_factory);
    }

    [Fact]
    public async Task CheckpointUpserts_NeverDoubleCountDailyUsage()
    {
        await _usageRepo.InitializeAsync();
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var app = await _usageRepo.UpsertApplicationAsync("code.exe", "Visual Studio Code", @"C:\code.exe", AppCategory.Productive, t0);

        var groupId = Guid.NewGuid().ToString("N");
        var date = new DateOnly(2026, 12, 21);

        // First checkpoint at 30s
        await _usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = groupId,
                AppId = app.Id,
                StartUtc = t0,
                EndUtc = t0.AddSeconds(30),
                LocalDate = "2026-12-21",
                LocalHour = 10,
                ActiveSeconds = 30,
                IdleSeconds = 0,
                EndReason = SessionEndReason.Checkpoint
            }
        ]);

        // Second checkpoint of the SAME logical session now at 75s
        await _usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = groupId,
                AppId = app.Id,
                StartUtc = t0,
                EndUtc = t0.AddSeconds(75),
                LocalDate = "2026-12-21",
                LocalHour = 10,
                ActiveSeconds = 75,
                IdleSeconds = 5,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var daily = await _usageRepo.GetDailyUsageAsync(date);
        Assert.Single(daily);
        Assert.Equal(75, daily[0].TotalActiveSeconds);
        Assert.Equal(5, daily[0].TotalIdleSeconds);
        Assert.Equal(1, daily[0].SessionCount);

        var hourly = await _usageRepo.GetHourlyActivityAsync(date);
        Assert.Equal(24, hourly.Count);
        Assert.Equal(75, hourly[10].ActiveSeconds);
    }

    [Fact]
    public async Task UserAssignedCategory_IsPreservedAcrossUpserts()
    {
        await _usageRepo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var app = await _usageRepo.UpsertApplicationAsync("chrome.exe", "Google Chrome", null, AppCategory.Neutral, now);
        await _usageRepo.UpdateApplicationCategoryAsync(app.Id, AppCategory.Education, userAssigned: true);

        var reupserted = await _usageRepo.UpsertApplicationAsync("chrome.exe", "Google Chrome", @"C:\chrome.exe", AppCategory.Entertainment, now.AddMinutes(5));
        Assert.Equal(AppCategory.Education, reupserted.Category);
        Assert.True(reupserted.IsCategoryUserAssigned);
    }

    [Fact]
    public async Task SettingsAndBackup_PersistAndRestoreCleanly()
    {
        await _usageRepo.InitializeAsync();

        var custom = new UserSettings
        {
            DailyGoalMinutes = 240,
            IdleThresholdSeconds = 60,
            ThemeMode = AppThemeMode.Light,
            MinimizeToTray = false
        };
        await _settingsRepo.SaveSettingsAsync(custom);

        var loaded = await _settingsRepo.GetSettingsAsync();
        Assert.Equal(240, loaded.DailyGoalMinutes);
        Assert.Equal(60, loaded.IdleThresholdSeconds);
        Assert.Equal(AppThemeMode.Light, loaded.ThemeMode);
        Assert.False(loaded.MinimizeToTray);

        var backupPath = await _usageRepo.CreateDatabaseBackupAsync(_options.BackupDirectory);
        Assert.True(File.Exists(backupPath));

        await _settingsRepo.ResetAllAsync();
        var reset = await _settingsRepo.GetSettingsAsync();
        Assert.Equal(360, reset.DailyGoalMinutes);
        Assert.Equal(AppThemeMode.Dark, reset.ThemeMode);
    }

    [Fact]
    public async Task PurgeHistoryOlderThan_DeletesOldAppAndWebsiteHistoryWhilePreservingRecent()
    {
        await _usageRepo.InitializeAsync();
        var websiteRepo = new SqliteWebsiteRepository(_factory);

        var oldTime = new DateTimeOffset(2025, 1, 10, 10, 0, 0, TimeSpan.Zero);
        var recentTime = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        var app = await _usageRepo.UpsertApplicationAsync("code.exe", "VS Code", null, AppCategory.Productive, oldTime);
        var site = await websiteRepo.UpsertWebsiteAsync("github.com", AppCategory.Productive, oldTime);

        await _usageRepo.PersistSessionsBatchAsync([
            new UsageSession { SessionGroupId = "old1", AppId = app.Id, StartUtc = oldTime, EndUtc = oldTime.AddMinutes(5), LocalDate = "2025-01-10", LocalHour = 10, ActiveSeconds = 300, EndReason = SessionEndReason.AppSwitched },
            new UsageSession { SessionGroupId = "rec1", AppId = app.Id, StartUtc = recentTime, EndUtc = recentTime.AddMinutes(10), LocalDate = "2026-12-20", LocalHour = 10, ActiveSeconds = 600, EndReason = SessionEndReason.AppSwitched }
        ]);

        await websiteRepo.RecordWebsiteActivityAsync(site.Id, "2025-01-10", 10, 120, 1, oldTime);
        await websiteRepo.RecordWebsiteActivityAsync(site.Id, "2026-12-20", 10, 240, 2, recentTime);

        await _usageRepo.PurgeHistoryOlderThanAsync(new DateOnly(2026, 1, 1));

        Assert.Empty(await _usageRepo.GetDailyUsageAsync(new DateOnly(2025, 1, 10)));
        Assert.Single(await _usageRepo.GetDailyUsageAsync(new DateOnly(2026, 12, 20)));
        Assert.Empty(await websiteRepo.GetDailyWebsiteUsageAsync(new DateOnly(2025, 1, 10)));
        Assert.Single(await websiteRepo.GetDailyWebsiteUsageAsync(new DateOnly(2026, 12, 20)));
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
            // Ignore locked SQLite pool cleanup in temp folder.
        }
    }
}
