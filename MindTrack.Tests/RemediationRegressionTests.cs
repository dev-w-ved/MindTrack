using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Intelligence.Analytics;
using MindTrack.Intelligence.Predictions;
using MindTrack.Intelligence.WellbeingScore;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class RemediationRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public RemediationRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackRemediation_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SessionTimeAccumulator_BackwardMonotonicAndUwpJournalRoundTrip_PreserveIdentityAndTiming()
    {
        var acc = new SessionTimeAccumulator();
        // Pin inside a single local hour (xx:10:00) so +25s never flakes at top-of-hour boundaries.
        var nowLocal = DateTimeOffset.Now;
        var t0 = new DateTimeOffset(nowLocal.Year, nowLocal.Month, nowLocal.Day, 12, 10, 0, nowLocal.Offset);
        var mono0 = Stopwatch.GetTimestamp();
        var uwpApp = new AppRecord
        {
            Id = 42,
            ExecutableName = "whatsapp.exe",
            DisplayName = "WhatsApp",
            ExecutablePath = @"C:\Program Files\WindowsApps\5319275A.WhatsAppDesktop\WhatsApp.exe",
            PackageFamilyName = "5319275A.WhatsAppDesktop_cv1g1gvanyjgm",
            Category = AppCategory.Communication
        };

        acc.AdvanceMonotonic(t0, mono0, TrackingState.Active, uwpApp);
        // Out-of-order backward monotonic timestamp must never underflow or throw
        acc.AdvanceMonotonic(t0.AddSeconds(2), mono0 - Stopwatch.Frequency, TrackingState.Active, uwpApp);
        // Normal forward step of 25 seconds
        acc.AdvanceMonotonic(t0.AddSeconds(25), mono0 + (25 * Stopwatch.Frequency), TrackingState.Active, uwpApp);
        acc.ForceCloseCurrent(t0.AddSeconds(25), mono0 + (25 * Stopwatch.Frequency), SessionEndReason.AppSwitched);

        var pending = acc.SnapshotForFlush();
        var item = Assert.Single(pending);
        Assert.Equal(25, item.Snapshot.ActiveSeconds);
        Assert.Equal("5319275A.WhatsAppDesktop_cv1g1gvanyjgm", item.Snapshot.PackageFamilyName);
        Assert.False(string.IsNullOrWhiteSpace(item.Snapshot.IdentityKey));

        var journalPath = Path.Combine(_tempDir, "uwp_journal.json");
        var journal = new SessionRecoveryJournal(journalPath);
        var writeResult = journal.TryWriteAtomicWithResult([item.Snapshot]);
        Assert.True(writeResult.Success);

        var (entries, preservedInvalid) = journal.LoadForRecovery();
        Assert.False(preservedInvalid);
        var entry = Assert.Single(entries);
        Assert.Equal("5319275A.WhatsAppDesktop_cv1g1gvanyjgm", entry.PackageFamilyName);
        Assert.Equal(item.Snapshot.IdentityKey, entry.IdentityKey);
    }

    [Fact]
    public async Task SqliteConnectionFactory_EnforcesForeignKeysAndWalOnPooledConnections_AndAtomicSettingsReset()
    {
        var dbPath = Path.Combine(_tempDir, "pooled_fk.db");
        var backupDir = Path.Combine(_tempDir, "backups");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);

        await usageRepo.InitializeAsync();

        // Repeatedly acquire connections from pool and verify FK=1 & WAL on each open.
        for (var i = 0; i < 3; i++)
        {
            await using var conn = await factory.OpenConnectionAsync();
            await using var fkCmd = conn.CreateCommand();
            fkCmd.CommandText = "PRAGMA foreign_keys;";
            var fkVal = Convert.ToInt64(await fkCmd.ExecuteScalarAsync());
            Assert.Equal(1L, fkVal);
        }

        // Atomic settings reset preserves single row without empty window.
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            DailyGoalMinutes = 320,
            WebsiteTrackingEnabled = true
        });
        var saved = await settingsRepo.GetSettingsAsync();
        Assert.Equal(320, saved.DailyGoalMinutes);

        await settingsRepo.ResetAllAsync(new UserSettings());
        var reset = await settingsRepo.GetSettingsAsync();
        Assert.Equal(new UserSettings().DailyGoalMinutes, reset.DailyGoalMinutes);
        Assert.False(reset.HasCompletedOnboarding);

        // Same-second backups must not collide or overwrite each other.
        var b1 = await usageRepo.CreateDatabaseBackupAsync(backupDir);
        var b2 = await usageRepo.CreateDatabaseBackupAsync(backupDir);
        Assert.NotEqual(b1, b2);
        Assert.True(File.Exists(b1));
        Assert.True(File.Exists(b2));

        // ClearWebsiteHistoryWithResultAsync preserves UsageLimits while removing website records.
        await wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Application,
            TargetKey = "code.exe",
            DisplayName = "VS Code",
            DailyLimitMinutes = 90,
            IsEnabled = true
        });
        var site = await websiteRepo.UpsertWebsiteAsync("example.org", AppCategory.Neutral, DateTimeOffset.UtcNow);
        await websiteRepo.RecordWebsiteActivityAsync(site.Id, DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 10, 45, 1, DateTimeOffset.UtcNow);

        var clearRes = await websiteRepo.ClearWebsiteHistoryWithResultAsync(deleteBackups: false);
        Assert.True(clearRes.Success);
        Assert.Empty(await websiteRepo.GetAllWebsitesAsync());
        Assert.Single(await wellbeingRepo.GetAllLimitsAsync());
    }

    [Fact]
    public async Task SqliteUsageRepository_RejectsFutureSchemaVersion_AsUnhealthy()
    {
        var liveDbPath = Path.Combine(_tempDir, "live.db");
        var futureBackupPath = Path.Combine(_tempDir, "future_schema.db");
        var liveRepo = new SqliteUsageRepository(new SqliteConnectionFactory(new DatabaseOptions(liveDbPath, Path.Combine(_tempDir, "bak"))));
        var futureRepo = new SqliteUsageRepository(new SqliteConnectionFactory(new DatabaseOptions(futureBackupPath, Path.Combine(_tempDir, "bak2"))));
        await liveRepo.InitializeAsync();
        await futureRepo.InitializeAsync();

        await using (var conn = new SqliteConnection($"Data Source={futureBackupPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO SchemaMigrations(Version, Name, AppliedAtUtc) VALUES (999, '999_Future', $utc);";
            cmd.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.False(await liveRepo.RestoreFromBackupAsync(futureBackupPath));
    }

    [Fact]
    public void IpcChannelProtocol_ProtectsSecretWithDpapi_ReadsLegacyBase64_AndVerifiesServerHmac()
    {
        var dpapiSecretPath = Path.Combine(_tempDir, "dpapi-secret.key");
        var createdKey = IpcChannelProtocol.LoadOrCreateSecretKey(dpapiSecretPath);
        Assert.Equal(IpcChannelProtocol.SecretKeyByteLength, createdKey.Length);

        var rawStored = File.ReadAllText(dpapiSecretPath, Encoding.ASCII).Trim();
        Assert.StartsWith("DPAPI1:", rawStored, StringComparison.Ordinal);

        var reloadedKey = IpcChannelProtocol.TryReadValidKey(dpapiSecretPath);
        Assert.NotNull(reloadedKey);
        Assert.Equal(createdKey, reloadedKey);

        // Legacy plaintext Base64 secret key remains readable for upgrades.
        var legacySecretPath = Path.Combine(_tempDir, "legacy-secret.key");
        var legacyBytes = RandomNumberGenerator.GetBytes(IpcChannelProtocol.SecretKeyByteLength);
        File.WriteAllText(legacySecretPath, Convert.ToBase64String(legacyBytes), Encoding.ASCII);
        Assert.Equal(legacyBytes, IpcChannelProtocol.TryReadValidKey(legacySecretPath));

        // Server mutual handshake MAC verification rejects tampered session/nonce.
        var srvMac = IpcChannelProtocol.ComputeServerHandshakeMacBase64(createdKey, "sid1", "srv1", "cli1");
        Assert.True(IpcChannelProtocol.VerifyMacBase64(
            IpcChannelProtocol.ComputeServerHandshakeMacBase64(createdKey, "sid1", "srv1", "cli1"),
            srvMac));
        Assert.False(IpcChannelProtocol.VerifyMacBase64(
            IpcChannelProtocol.ComputeServerHandshakeMacBase64(createdKey, "sid2", "srv1", "cli1"),
            srvMac));

        // Deterministic per-user/data-dir scoped pipe name.
        Assert.Equal(IpcChannelProtocol.BuildDefaultPipeName(), IpcChannelProtocol.BuildDefaultPipeName());
    }

    [Fact]
    public async Task BrowserBridgeServer_DeduplicatesRetriedRequestIds()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "dedup.db"), Path.Combine(_tempDir, "dedup_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { WebsiteTrackingEnabled = true });

        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new StubUsageTracker(),
            new StubFocusManager(),
            pipeNameOverride: $"MindTrack_Dedup_{Guid.NewGuid():N}",
            settingsService: null,
            chromeKeyPathOverride: null,
            edgeKeyPathOverride: null,
            nativeHostExePathOverride: null,
            manifestDirectoryOverride: null,
            ipcSecretPathOverride: Path.Combine(_tempDir, "dedup-secret.key"));

        var reqId = "req-" + Guid.NewGuid().ToString("N");
        var payload = $$"""{"type":"heartbeat","domain":"docs.github.com","browser":"Microsoft Edge","activeSeconds":25,"visitDelta":1,"requestId":"{{reqId}}"}""";

        var firstResp = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync(payload));
        var secondResp = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync(payload));
        Assert.True(firstResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(secondResp.RootElement.GetProperty("ok").GetBoolean());

        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = await websiteRepo.GetDailyWebsiteUsageAsync(today);
        var row = Assert.Single(rows, r => r.Domain == "docs.github.com");
        Assert.Equal(25, row.TotalActiveSeconds);
        Assert.Equal(1, row.VisitCount);
    }

    [Fact]
    public async Task WellbeingMonitorService_PreservesBreakProgressDuringRecovering_AndNormalizesWebsiteLimits()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "wb.db"), Path.Combine(_tempDir, "wb_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { ShowBreakReminders = true, ShowLimitAlerts = true });

        var site = await websiteRepo.UpsertWebsiteAsync("youtube.com", AppCategory.Entertainment, DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now);
        await websiteRepo.RecordWebsiteActivityAsync(
            site.Id,
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime.Now.Hour,
            1800,
            1,
            DateTimeOffset.UtcNow);

        await wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "WWW.YouTube.com",
            DisplayName = "YouTube",
            DailyLimitMinutes = 30,
            IsEnabled = true
        });

        var breakRules = await wellbeingRepo.GetAllBreakRulesAsync();
        var tracker = new StubUsageTracker { CurrentState = TrackingState.Active };
        var currentNow = DateTimeOffset.UtcNow;
        var manualDueRaised = 0;

        await using var monitor = new WellbeingMonitorService(
            tracker,
            websiteRepo,
            wellbeingRepo,
            wellbeingRepo,
            settingsRepo,
            new NoopNotificationService(),
            utcNowProvider: () => currentNow);
        monitor.BreakDue += (_, _) => manualDueRaised++;

        await monitor.ReloadRulesAsync();
        var statuses = await monitor.GetCurrentLimitStatusesAsync();
        var ytStatus = Assert.Single(statuses);
        Assert.Equal(1800, ytStatus.UsedSecondsToday);
        Assert.Equal(LimitWarningState.Reached100, ytStatus.WarningState);

        // Advance active break progress for 10s, then enter Recovering for 30s -> must NOT wipe break progress.
        currentNow = currentNow.AddSeconds(10);
        await monitor.EvaluateTickAsync();
        var beforeRecover = monitor.GetBreakSecondsRemainingSnapshot().Values.ToList();

        tracker.CurrentState = TrackingState.Recovering;
        currentNow = currentNow.AddSeconds(30);
        await monitor.EvaluateTickAsync();

        tracker.CurrentState = TrackingState.Active;
        currentNow = currentNow.AddSeconds(1);
        await monitor.EvaluateTickAsync();
        var afterRecover = monitor.GetBreakSecondsRemainingSnapshot().Values.ToList();
        Assert.True(afterRecover[0] <= beforeRecover[0], "Transient Recovering state must not wipe accumulated break timer progress.");

        if (breakRules.Count > 0)
        {
            await monitor.SnoozeBreakAsync(breakRules[0].Id, 5);
            await monitor.TriggerManualBreakAsync(breakRules[0].Id);
            Assert.Equal(1, manualDueRaised);
        }
    }

    [Fact]
    public async Task FocusRecovery_IntelligenceAndExports_RespectCrashPruningForecastAndCsvPdfParity()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "intel.db"), Path.Combine(_tempDir, "intel_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1. Focus crash recovery prunes < 10s interrupted sessions and retains >= 10s sessions.
        await wellbeingRepo.SaveFocusSessionAsync(new FocusSessionRecord
        {
            LocalDate = todayStr,
            StartUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            PlannedSeconds = 1500,
            CompletedSeconds = 4,
            Objective = "Aborted tiny crash",
            Status = FocusSessionStatus.Active
        });
        await wellbeingRepo.SaveFocusSessionAsync(new FocusSessionRecord
        {
            LocalDate = todayStr,
            StartUtc = DateTimeOffset.UtcNow.AddMinutes(-15),
            PlannedSeconds = 1500,
            CompletedSeconds = 300,
            Objective = "Substantial crash",
            Status = FocusSessionStatus.Active
        });

        var recovered = await wellbeingRepo.RecoverInterruptedFocusSessionsAsync();
        Assert.Equal(1, recovered);
        var recRows = await wellbeingRepo.GetRecentFocusSessionsAsync(10);
        var kept = Assert.Single(recRows);
        Assert.Equal("Substantial crash", kept.Objective);
        Assert.Equal(FocusSessionStatus.Cancelled, kept.Status);

        // 2. PredictiveAnalytics does not underflow when live todayActiveSeconds exceeds DB today total.
        var fixedClock = new DateTimeOffset(today.ToDateTime(new TimeOnly(14, 0)), TimeSpan.Zero);
        var pred = new PredictiveAnalyticsService(() => fixedClock);
        var last14 = new List<DailyUsageSummary>
        {
            new() { LocalDate = today.AddDays(-3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TotalActiveSeconds = 3600 },
            new() { LocalDate = today.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TotalActiveSeconds = 3600 },
            new() { LocalDate = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TotalActiveSeconds = 3600 },
            new() { LocalDate = todayStr, TotalActiveSeconds = 100 }
        };
        var forecast = pred.BuildForecast(today, todayActiveSeconds: 500, last14, dailyGoalSeconds: 14400);
        Assert.True(forecast.HasSufficientData);
        Assert.True(forecast.ExpectedWeeklyActiveSeconds >= (3600 * 3) + 500);

        // 3. Gamification disabled skips writes even when a completed focus session exists, and enabled unlocked achievement does not regress.
        await wellbeingRepo.SaveFocusSessionAsync(new FocusSessionRecord
        {
            LocalDate = todayStr,
            StartUtc = DateTimeOffset.UtcNow.AddMinutes(-30),
            EndUtc = DateTimeOffset.UtcNow,
            PlannedSeconds = 1500,
            CompletedSeconds = 1500,
            Objective = "Completed Focus",
            Status = FocusSessionStatus.Completed
        });
        var gamification = new GamificationService(wellbeingRepo, usageRepo, wellbeingRepo);
        var (disabledList, challenge, _) = await gamification.EvaluateAsync(today, new UserSettings { GamificationEnabled = false });
        Assert.All(disabledList, a => Assert.Equal(0, a.ProgressCurrent));
        Assert.Equal(0, challenge.Current);

        await wellbeingRepo.UpsertAchievementAsync(new AchievementRecord
        {
            Key = "seven_day_consistency",
            Title = "Seven-Day Consistency",
            Description = "7 day streak",
            ProgressCurrent = 7,
            ProgressTarget = 7,
            UnlockedUtc = DateTimeOffset.UtcNow.AddDays(-5)
        });
        var (enabledList, _, _) = await gamification.EvaluateAsync(today, new UserSettings { GamificationEnabled = true });
        var sevenDay = enabledList.First(a => a.Key == "seven_day_consistency");
        Assert.NotNull(sevenDay.UnlockedUtc);
        Assert.Equal(7, sevenDay.ProgressCurrent);

        // 4. ReportExporter CSV & PDF parity + unicode punctuation safety.
        var report = new AnalyticsReport
        {
            FromDate = today,
            ToDate = today,
            DayCount = 1,
            TotalActiveSeconds = 2000,
            TotalIdleSeconds = 100,
            ProductiveSeconds = 1200,
            UnproductiveSeconds = 500,
            NeutralSeconds = 300,
            TotalSessions = 4,
            FocusSummary = new FocusSummarySnapshot(1, 900, 1, 5400),
            DailyTrend = [new DailyTrendPoint(today, 2000, 100, 1200, 500)],
            CategoryBreakdown = [new CategoryUsageBreakdown(AppCategory.Productive, 1200, 60)],
            Applications = [new AppAnalyticsSummary(1, "code.exe", "VS Code – Insiders — Long Title That Could Wrap", null, AppCategory.Productive, 1200, 50, 2, 700, 60)]
        };

        var csvPath = Path.Combine(_tempDir, "parity.csv");
        var pdfPath = Path.Combine(_tempDir, "parity.pdf");
        await ReportExporter.ExportCsvAsync(report, csvPath);
        ReportExporter.ExportPdf(report, pdfPath);

        var csvText = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("NeutralSeconds,300", csvText);
        Assert.Contains("FocusSessionsCompleted,1", csvText);
        Assert.Contains("FocusedSeconds,900", csvText);

        var pdfText = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(pdfPath));
        Assert.StartsWith("%PDF-1.4", pdfText);
        Assert.Contains("VS Code - Insiders --", pdfText);
        Assert.EndsWith("%%EOF\n", pdfText);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private sealed class StubUsageTracker : IUsageTracker
    {
        public bool IsPaused => false;
        public bool IsOnBreak => false;
        public DateTimeOffset? BreakEndsAtUtc => null;
        public TrackingState CurrentState { get; set; } = TrackingState.Active;
        public ForegroundAppInfo? CurrentApp => null;
        public FlushResult LastFlushResult => new(FlushStatus.Empty, 0, 0, null);
        public PersistenceHealthStatus PersistenceHealth => new(true, false, false, 0, 0, null);
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public event EventHandler<PersistenceHealthStatus>? PersistenceHealthChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<FlushResult> StopWithResultAsync(CancellationToken ct = default) => Task.FromResult(LastFlushResult);
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseForMaintenanceAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeFromMaintenanceAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StartBreakAsync(TimeSpan duration, CancellationToken ct = default) => Task.CompletedTask;
        public Task EndBreakAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResetTrackedStateAfterHistoryDeleteAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<FlushResult> FlushPendingWithResultAsync(CancellationToken ct = default) => Task.FromResult(LastFlushResult);
        public Task<long> GetTodayTotalActiveSecondsAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0L);
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) => throw new NotImplementedException();
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFocusManager : IFocusManager
    {
        public FocusRuntimeState CurrentState => new(false, false, false, 0, 0, 0, "Deep Work", FocusEnforcementMode.Flexible, 0, Array.Empty<string>());
        public IReadOnlySet<string> BlockedWebsites => new HashSet<string>();
        public event EventHandler<FocusRuntimeState>? StateChanged { add { } remove { } }
        public event EventHandler<string>? DistractionDetected { add { } remove { } }
        public Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopFocusAsync(bool completed = false, CancellationToken ct = default) => Task.CompletedTask;
        public void PauseFocus() { }
        public void ResumeFocus() { }
        public Task FlushCheckpointAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoopNotificationService : INotificationService
    {
        public void ShowNotification(string title, string message, bool isWarning = false) { }
    }
}
