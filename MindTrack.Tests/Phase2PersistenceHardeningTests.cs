using System.Data.Common;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Migrations;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class Phase2PersistenceHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public Phase2PersistenceHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackPhase2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    // -------------------------------------------------------------------------
    // F-01: Flush results, retries, shutdown recovery journal, startup replay
    // -------------------------------------------------------------------------

    [Fact]
    public async Task F01_FlushPendingWithResult_DistinguishesEmptyPersistedAndCanceled()
    {
        var dbDir = Path.Combine(_tempDir, "f01_basic");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);

        var fg = new StubForegroundMonitor
        {
            Current = new ForegroundAppInfo(101, "code.exe", "VS Code", null, DateTimeOffset.UtcNow)
        };
        var idle = new StubIdleDetector();
        var sys = new StubSystemMonitor();

        await using var engine = new UsageTrackingEngine(
            fg, idle, sys, usageRepo, settingsRepo, new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        await engine.StartAsync();

        var empty = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.Empty, empty.Status);
        Assert.True(empty.IsSuccess);

        await Task.Delay(1100);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(100);

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        var canceled = await engine.FlushPendingWithResultAsync(canceledCts.Token);
        Assert.Equal(FlushStatus.Canceled, canceled.Status);
        Assert.False(canceled.IsSuccess);

        var persisted = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.Persisted, persisted.Status);
        Assert.True(persisted.PersistedCount >= 1);
        Assert.Equal(1, persisted.AttemptCount);

        var stopRes = await engine.StopWithResultAsync();
        Assert.True(stopRes.IsSuccess);
    }

    [Fact]
    public async Task F01_TransientBusyFailure_RetriesAndRecoversWithoutLosingPendingData()
    {
        var dbDir = Path.Combine(_tempDir, "f01_retry");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var faultRepo = new FaultInjectingUsageRepository(innerRepo)
        {
            FailuresBeforeSuccess = 2,
            InjectedExceptionFactory = () => new FakeSqliteException(5, "database is locked (SQLITE_BUSY)")
        };

        var fg = new StubForegroundMonitor
        {
            Current = new ForegroundAppInfo(101, "notepad.exe", "Notepad", null, DateTimeOffset.UtcNow)
        };
        var idle = new StubIdleDetector();
        var sys = new StubSystemMonitor();

        await using var engine = new UsageTrackingEngine(
            fg, idle, sys, faultRepo, settingsRepo, new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        await engine.StartAsync();
        await Task.Delay(1100);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(100);

        var result = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.Persisted, result.Status);
        Assert.Equal(3, result.AttemptCount);
        Assert.True(result.PersistedCount >= 1);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = await innerRepo.GetDailyUsageAsync(today);
        Assert.Contains(rows, r => r.ExecutableName == "notepad.exe" && r.TotalActiveSeconds >= 1);
    }

    [Fact]
    public async Task F01_PermanentFailure_DoesNotBurnRetriesAndPreservesPendingData()
    {
        var dbDir = Path.Combine(_tempDir, "f01_perm");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var faultRepo = new FaultInjectingUsageRepository(innerRepo)
        {
            FailuresBeforeSuccess = 10,
            InjectedExceptionFactory = () => new FakeSqliteException(13, "database or disk is full (SQLITE_FULL)")
        };

        var fg = new StubForegroundMonitor
        {
            Current = new ForegroundAppInfo(101, "code.exe", "VS Code", null, DateTimeOffset.UtcNow)
        };

        await using var engine = new UsageTrackingEngine(
            fg, new StubIdleDetector(), new StubSystemMonitor(), faultRepo, settingsRepo,
            new Milestone1InsightsService(), flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        await engine.StartAsync();
        await Task.Delay(1100);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(100);

        var result = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.PermanentFailure, result.Status);
        Assert.Equal(1, result.AttemptCount);
        Assert.Equal(TrackingState.Error, engine.CurrentState);
        Assert.NotEmpty(await engine.GetTodayActiveSecondsByAppAsync(DateOnly.FromDateTime(DateTime.Now)));
    }

    [Fact]
    public async Task F01_FailedShutdownFlush_JournalsPendingSlicesAndReplaysOnceOnNextStart()
    {
        var dbDir = Path.Combine(_tempDir, "f01_journal");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var faultRepo = new FaultInjectingUsageRepository(innerRepo)
        {
            FailuresBeforeSuccess = 999,
            InjectedExceptionFactory = () => new FakeSqliteException(5, "simulated shutdown lock")
        };

        var fg = new StubForegroundMonitor
        {
            Current = new ForegroundAppInfo(101, "brave.exe", "Brave", null, DateTimeOffset.UtcNow)
        };

        await using (var engine1 = new UsageTrackingEngine(
            fg, new StubIdleDetector(), new StubSystemMonitor(), faultRepo, settingsRepo,
            new Milestone1InsightsService(), flushRetryBaseDelay: TimeSpan.FromMilliseconds(5)))
        {
            await engine1.StartAsync();
            await Task.Delay(1200);

            var stopRes = await engine1.StopWithResultAsync();
            Assert.Equal(FlushStatus.TransientFailure, stopRes.Status);
            Assert.True(stopRes.JournaledToDisk);
            Assert.Equal(TrackingState.Error, engine1.CurrentState);
        }

        var journalPath = Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName);
        Assert.True(File.Exists(journalPath));

        // Second start with healthy repository must replay and remove the journal without duplicating slices.
        var today = DateOnly.FromDateTime(DateTime.Now);
        await using (var engine2 = new UsageTrackingEngine(
            fg, new StubIdleDetector(), new StubSystemMonitor(), innerRepo, settingsRepo,
            new Milestone1InsightsService(), flushRetryBaseDelay: TimeSpan.FromMilliseconds(5)))
        {
            await engine2.StartAsync();
            Assert.False(File.Exists(journalPath));

            var rowsAfterReplay = await innerRepo.GetDailyUsageAsync(today);
            var braveRow = Assert.Single(rowsAfterReplay, r => r.ExecutableName == "brave.exe");
            Assert.True(braveRow.TotalActiveSeconds >= 1);
            await engine2.StopAsync();
        }
    }

    [Fact]
    public async Task F01_CorruptRecoveryJournal_IsPreservedForDiagnosisNotSilentlyDeleted()
    {
        var dbDir = Path.Combine(_tempDir, "f01_corrupt_journal");
        Directory.CreateDirectory(dbDir);
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);

        var journalPath = Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName);
        await File.WriteAllTextAsync(journalPath, "{ this is corrupt json !!");

        await using var engine = new UsageTrackingEngine(
            new StubForegroundMonitor(), new StubIdleDetector(), new StubSystemMonitor(),
            usageRepo, settingsRepo, new Milestone1InsightsService());

        await engine.StartAsync();
        await engine.StopAsync();

        Assert.False(File.Exists(journalPath));
        Assert.NotEmpty(Directory.GetFiles(dbDir, "pending-sessions.corrupt.*.json"));
    }

    // -------------------------------------------------------------------------
    // F-02: Complete data retention across FocusSessions and orphaned metadata
    // -------------------------------------------------------------------------

    [Fact]
    public async Task F02_PurgeHistoryOlderThan_DeletesOldFocusAndOrphanMetadata_WhilePreservingRetainedAndToday()
    {
        var dbDir = Path.Combine(_tempDir, "f02_retention");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var oldUtc = new DateTimeOffset(2025, 3, 1, 10, 0, 0, TimeSpan.Zero);
        var retainCutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-30);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd");
        var nowUtc = DateTimeOffset.UtcNow;

        // Orphan app + site used only in old period
        var oldOnlyApp = await usageRepo.UpsertApplicationAsync("oldonly.exe", "Old Only", null, AppCategory.Neutral, oldUtc);
        var retainedApp = await usageRepo.UpsertApplicationAsync("retained.exe", "Retained App", null, AppCategory.Productive, oldUtc);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = "old-app-1",
                AppId = oldOnlyApp.Id,
                StartUtc = oldUtc,
                EndUtc = oldUtc.AddMinutes(5),
                LocalDate = "2025-03-01",
                LocalHour = 10,
                ActiveSeconds = 300,
                EndReason = SessionEndReason.AppSwitched
            },
            new UsageSession
            {
                SessionGroupId = "today-app-1",
                AppId = retainedApp.Id,
                StartUtc = nowUtc.AddMinutes(-5),
                EndUtc = nowUtc,
                LocalDate = todayStr,
                LocalHour = nowUtc.ToLocalTime().Hour,
                ActiveSeconds = 300,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var oldSite = await websiteRepo.UpsertWebsiteAsync("old-site.example", AppCategory.Social, oldUtc);
        var recentSite = await websiteRepo.UpsertWebsiteAsync("recent-site.example", AppCategory.Productive, nowUtc);
        await websiteRepo.RecordWebsiteActivityAsync(oldSite.Id, "2025-03-01", 10, 120, 1, oldUtc);
        await websiteRepo.RecordWebsiteActivityAsync(recentSite.Id, todayStr, nowUtc.ToLocalTime().Hour, 180, 2, nowUtc);

        // Old focus session + today focus session
        await wellbeingRepo.SaveFocusSessionAsync(new FocusSessionRecord
        {
            LocalDate = "2025-03-01",
            StartUtc = oldUtc,
            EndUtc = oldUtc.AddMinutes(25),
            PlannedSeconds = 1500,
            CompletedSeconds = 1500,
            Objective = "Old Task",
            Status = FocusSessionStatus.Completed
        });
        await wellbeingRepo.SaveFocusSessionAsync(new FocusSessionRecord
        {
            LocalDate = todayStr,
            StartUtc = nowUtc.AddMinutes(-25),
            EndUtc = nowUtc,
            PlannedSeconds = 1500,
            CompletedSeconds = 1500,
            Objective = "Today Task",
            Status = FocusSessionStatus.Completed
        });

        var result = await usageRepo.PurgeHistoryOlderThanWithResultAsync(retainCutoff);
        Assert.True(result.Success);
        Assert.True(result.FocusSessionsDeleted >= 1);
        Assert.True(result.OrphanedAppsDeleted >= 1);
        Assert.True(result.OrphanedWebsitesDeleted >= 1);

        var remainingApps = await usageRepo.GetAllApplicationsAsync();
        Assert.DoesNotContain(remainingApps, a => a.ExecutableName == "oldonly.exe");
        Assert.Contains(remainingApps, a => a.ExecutableName == "retained.exe");

        var remainingSites = await websiteRepo.GetAllWebsitesAsync();
        Assert.DoesNotContain(remainingSites, w => w.Domain == "old-site.example");
        Assert.Contains(remainingSites, w => w.Domain == "recent-site.example");

        var remainingFocus = await wellbeingRepo.GetRecentFocusSessionsAsync(20);
        Assert.Single(remainingFocus);
        Assert.Equal("Today Task", remainingFocus[0].Objective);

        // Repeated execution is clean and idempotent
        var secondResult = await usageRepo.PurgeHistoryOlderThanWithResultAsync(retainCutoff);
        Assert.True(secondResult.Success);
        Assert.Equal(0, secondResult.TotalDeleted);
    }

    // -------------------------------------------------------------------------
    // F-03: Complete deletion of backups, pre-restore snapshots, temps, journals
    // -------------------------------------------------------------------------

    [Fact]
    public async Task F03_DeleteAllUsageHistoryWithResult_DeletesAllManagedCopiesAndReportsLocks()
    {
        var dbDir = Path.Combine(_tempDir, "f03_delete");
        var backupDir = Path.Combine(dbDir, "backups");
        var options = new DatabaseOptions(Path.Combine(dbDir, "mindtrack.db"), backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        await usageRepo.InitializeAsync();

        var backup1 = await usageRepo.CreateDatabaseBackupAsync(backupDir);
        var preRestore = Path.Combine(backupDir, "mindtrack-pre-restore-20261224-120000-abcdef.db");
        var tempStage = Path.Combine(backupDir, ".mindtrack-backup-orphan.tmp");
        var unrelated = Path.Combine(backupDir, "notes.txt");
        var journal = Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName);

        File.Copy(backup1, preRestore, overwrite: true);
        await File.WriteAllBytesAsync(tempStage, [1, 2, 3]);
        await File.WriteAllTextAsync(unrelated, "keep me");
        await File.WriteAllTextAsync(journal, "{}");

        // Complete deletion succeeds and removes pre-restore, backup, temp, journal, keeping unrelated file
        var complete = await usageRepo.DeleteAllUsageHistoryWithResultAsync(deleteBackups: true, deleteLimits: true);
        Assert.True(complete.Success);
        Assert.Empty(complete.FailedFiles);
        Assert.False(File.Exists(backup1));
        Assert.False(File.Exists(preRestore));
        Assert.False(File.Exists(tempStage));
        Assert.False(File.Exists(journal));
        Assert.True(File.Exists(unrelated));

        // Simulate locked pre-restore backup -> partial failure explicitly reported
        var lockedBackup = Path.Combine(backupDir, "mindtrack-pre-restore-20261225-010000-112233.db");
        await File.WriteAllBytesAsync(lockedBackup, [9, 8, 7]);
        using (var lockStream = new FileStream(lockedBackup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var partial = await usageRepo.DeleteAllUsageHistoryWithResultAsync(deleteBackups: true, deleteLimits: true);
            Assert.False(partial.Success);
            Assert.Contains(partial.FailedFiles, f => string.Equals(f.FilePath, lockedBackup, StringComparison.OrdinalIgnoreCase));
        }

        // Missing backup directory does not fail
        Directory.Delete(backupDir, recursive: true);
        var noBackupDirRes = await usageRepo.DeleteAllUsageHistoryWithResultAsync(deleteBackups: true, deleteLimits: false);
        Assert.True(noBackupDirRes.Success);
    }

    [Fact]
    public void Journal_MultiSegmentWritesOver500EntriesWithoutTruncation_AndReplaysAndCleansAllSegments()
    {
        var dir = Path.Combine(_tempDir, "journal_multiseg");
        var journal = new SessionRecoveryJournal(dir);
        var start = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

        var entries = Enumerable.Range(0, 1150)
            .Select(i => new UsageSession
            {
                SessionGroupId = $"seg-{i}",
                AppId = 1,
                ExecutableName = "code.exe",
                DisplayName = "VS Code",
                Category = AppCategory.Productive,
                StartUtc = start.AddSeconds(i * 5),
                EndUtc = start.AddSeconds(i * 5 + 4),
                LocalDate = "2026-12-25",
                LocalHour = 9,
                ActiveSeconds = 4,
                IdleSeconds = 0,
                EndReason = SessionEndReason.AppSwitched
            })
            .ToList();

        var writeRes = journal.TryWriteAtomicWithResult(entries);
        Assert.True(writeRes.Success);
        Assert.False(writeRes.LimitExceeded);
        Assert.Equal(1150, writeRes.SavedEntries);
        Assert.True(File.Exists(Path.Combine(dir, SessionRecoveryJournal.JournalFileName)));
        Assert.True(Directory.Exists(Path.Combine(dir, "pending-sessions.gen.00000001")));
        Assert.True(File.Exists(Path.Combine(dir, "pending-sessions.gen.00000001", "seg-0000.json")));
        Assert.True(File.Exists(Path.Combine(dir, "pending-sessions.gen.00000001", "seg-0001.json")));
        Assert.True(File.Exists(Path.Combine(dir, "pending-sessions.gen.00000001", "seg-0002.json")));

        var (loaded, preservedInvalid) = journal.LoadForRecovery();
        Assert.False(preservedInvalid);
        Assert.Equal(1150, loaded.Count);
        Assert.Equal("seg-0", loaded[0].SessionGroupId);
        Assert.Equal("seg-1149", loaded[^1].SessionGroupId);

        journal.RemoveAfterConfirmedPersist();
        Assert.False(journal.Exists);
        Assert.Empty(Directory.GetFiles(dir, "pending-sessions.journal*"));
        Assert.Empty(Directory.GetDirectories(dir, "pending-sessions.gen.*"));
    }

    [Fact]
    public void Journal_FailureWhileWritingSegment_RollsBackStagingAndPreservesPreviousGeneration()
    {
        var dir = Path.Combine(_tempDir, "journal_fault_write");
        var t0 = new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);
        var gen1 = MakeSampleSessions("g1", 3, t0, 15);

        var baseline = new SessionRecoveryJournal(dir, maxSegmentEntries: 2);
        Assert.True(baseline.TryWriteAtomicWithResult(gen1).Success);

        var hooks = new SessionRecoveryJournal.JournalTestHooks
        {
            BeforeSegmentWrite = idx =>
            {
                if (idx == 1)
                    throw new IOException("Simulated I/O fault writing segment 1.");
            }
        };
        var faulty = new SessionRecoveryJournal(dir, maxSegmentEntries: 2, testHooks: hooks);
        var gen2 = MakeSampleSessions("g2", 4, t0.AddMinutes(5), 20);
        var res = faulty.TryWriteAtomicWithResult(gen2);

        Assert.False(res.Success);
        Assert.Empty(Directory.GetDirectories(dir, "pending-sessions.staging.*"));
        Assert.Empty(Directory.GetDirectories(dir, "pending-sessions.gen.00000002"));
        Assert.True(Directory.Exists(Path.Combine(dir, "pending-sessions.gen.00000001")));

        var (recovered, invalid) = new SessionRecoveryJournal(dir, maxSegmentEntries: 2).LoadForRecovery();
        Assert.False(invalid);
        Assert.Equal(3, recovered.Count);
        Assert.All(recovered, r => Assert.StartsWith("g1-", r.SessionGroupId));
    }

    [Fact]
    public void Journal_FailureDuringSegmentPromotion_RollsBackPartialGenerationAndPreservesPreviousGeneration()
    {
        var dir = Path.Combine(_tempDir, "journal_fault_promote");
        var t0 = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        var gen1 = MakeSampleSessions("g1", 2, t0, 12);

        Assert.True(new SessionRecoveryJournal(dir, maxSegmentEntries: 1).TryWriteAtomicWithResult(gen1).Success);

        var hooks = new SessionRecoveryJournal.JournalTestHooks
        {
            BeforeSegmentPromote = idx =>
            {
                if (idx == 1)
                    throw new IOException("Simulated fault promoting segment 1.");
            }
        };
        var faulty = new SessionRecoveryJournal(dir, maxSegmentEntries: 1, testHooks: hooks);
        var res = faulty.TryWriteAtomicWithResult(MakeSampleSessions("g2", 2, t0.AddMinutes(10), 25));

        Assert.False(res.Success);
        Assert.Empty(Directory.GetDirectories(dir, "pending-sessions.gen.00000002"));
        Assert.Empty(Directory.GetDirectories(dir, "pending-sessions.staging.*"));

        var (recovered, _) = new SessionRecoveryJournal(dir, maxSegmentEntries: 1).LoadForRecovery();
        Assert.Equal(2, recovered.Count);
        Assert.All(recovered, r => Assert.StartsWith("g1-", r.SessionGroupId));
    }

    [Fact]
    public void Journal_FailureDuringManifestUpdate_PreservesPreviousCommittedGeneration()
    {
        var dir = Path.Combine(_tempDir, "journal_fault_manifest");
        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var gen1 = MakeSampleSessions("g1", 3, t0, 18);

        Assert.True(new SessionRecoveryJournal(dir, maxSegmentEntries: 2).TryWriteAtomicWithResult(gen1).Success);

        var hooks = new SessionRecoveryJournal.JournalTestHooks
        {
            BeforeManifestUpdate = _ => throw new IOException("Simulated fault updating manifest.")
        };
        var faulty = new SessionRecoveryJournal(dir, maxSegmentEntries: 2, testHooks: hooks);
        var res = faulty.TryWriteAtomicWithResult(MakeSampleSessions("g2", 3, t0.AddMinutes(10), 30));

        Assert.False(res.Success);
        Assert.Empty(Directory.GetDirectories(dir, "pending-sessions.gen.00000002"));

        var (recovered, _) = new SessionRecoveryJournal(dir, maxSegmentEntries: 2).LoadForRecovery();
        Assert.Equal(3, recovered.Count);
        Assert.All(recovered, r => Assert.StartsWith("g1-", r.SessionGroupId));
    }

    [Fact]
    public void Journal_RestartAfterInterruptedGenerationUpdate_RecoversPreviousGenerationAndCleansAbandoned()
    {
        var dir = Path.Combine(_tempDir, "journal_interrupted");
        var t0 = new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero);
        var gen1 = MakeSampleSessions("g1", 3, t0, 20);

        Assert.True(new SessionRecoveryJournal(dir, maxSegmentEntries: 2).TryWriteAtomicWithResult(gen1).Success);

        // Simulate crash mid-update: Gen 2 promoted partially + staging leftover + corrupt primary + valid prev backup manifest.
        var gen2Dir = Path.Combine(dir, "pending-sessions.gen.00000002");
        var stagingDir = Path.Combine(dir, "pending-sessions.staging.00000003.deadbeef");
        Directory.CreateDirectory(gen2Dir);
        Directory.CreateDirectory(stagingDir);
        File.WriteAllText(Path.Combine(gen2Dir, "seg-0000.json"), "{\"partial\":true}");
        File.WriteAllText(Path.Combine(stagingDir, "seg-0000.json"), "{}");

        var manifestPath = Path.Combine(dir, SessionRecoveryJournal.JournalFileName);
        var prevManifestPath = Path.Combine(dir, "pending-sessions.journal.prev.json");
        File.Copy(manifestPath, prevManifestPath, overwrite: true);
        File.WriteAllText(manifestPath, "{ interrupted manifest write !");

        // Simulated restart with fresh SessionRecoveryJournal instance:
        var restarted = new SessionRecoveryJournal(dir, maxSegmentEntries: 2);
        var (recovered, preservedInvalid) = restarted.LoadForRecovery();

        Assert.True(preservedInvalid);
        Assert.Equal(3, recovered.Count);
        Assert.All(recovered, r => Assert.StartsWith("g1-", r.SessionGroupId));
        Assert.NotEmpty(Directory.GetFiles(dir, "pending-sessions.corrupt.*.json"));
        // Abandoned uncommitted Gen 2 and staging cleaned up only after confirming valid Gen 1 existed.
        Assert.False(Directory.Exists(gen2Dir));
        Assert.False(Directory.Exists(stagingDir));
        Assert.True(Directory.Exists(Path.Combine(dir, "pending-sessions.gen.00000001")));
    }

    [Fact]
    public void Journal_NoValidActiveGeneration_PreservesAbandonedArtifactsInsteadOfBlindlyDeleting()
    {
        var dir = Path.Combine(_tempDir, "journal_no_valid_gen");
        var orphanGenDir = Path.Combine(dir, "pending-sessions.gen.00000001");
        Directory.CreateDirectory(orphanGenDir);
        var partialFile = Path.Combine(orphanGenDir, "seg-0000.json");
        File.WriteAllText(partialFile, "{corrupt-uncommitted}");
        File.WriteAllText(Path.Combine(dir, SessionRecoveryJournal.JournalFileName), "{bad manifest}");

        var journal = new SessionRecoveryJournal(dir);
        var (recovered, preservedInvalid) = journal.LoadForRecovery();

        Assert.Empty(recovered);
        Assert.True(preservedInvalid);
        // Without a valid active generation, uncommitted generation directory is not silently deleted.
        Assert.True(Directory.Exists(orphanGenDir));
        Assert.True(File.Exists(partialFile));
    }

    [Fact]
    public async Task Journal_MultiGenerationMergeAndEngineReplay_PersistsExactTotalsWithoutDuplicates()
    {
        var dbDir = Path.Combine(_tempDir, "journal_nodup_replay");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await repo.InitializeAsync();

        var localDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);

        var journalWriter = new SessionRecoveryJournal(dbDir, maxSegmentEntries: 1);
        Assert.True(journalWriter.TryWriteAtomicWithResult([
            new UsageSession
            {
                SessionGroupId = "nodup-1",
                ExecutableName = "code.exe",
                DisplayName = "VS Code",
                Category = AppCategory.Productive,
                StartUtc = t0,
                EndUtc = t0.AddSeconds(30),
                LocalDate = localDate,
                LocalHour = t0.ToLocalTime().Hour,
                ActiveSeconds = 30,
                EndReason = SessionEndReason.AppSwitched
            }
        ]).Success);

        // Gen 2 updates nodup-1 to 45s and adds nodup-2 (20s) across 2 segments.
        Assert.True(journalWriter.TryWriteAtomicWithResult([
            new UsageSession
            {
                SessionGroupId = "nodup-1",
                ExecutableName = "code.exe",
                DisplayName = "VS Code",
                Category = AppCategory.Productive,
                StartUtc = t0,
                EndUtc = t0.AddSeconds(45),
                LocalDate = localDate,
                LocalHour = t0.ToLocalTime().Hour,
                ActiveSeconds = 45,
                AllowMetricOverwrite = true,
                EndReason = SessionEndReason.Shutdown
            },
            new UsageSession
            {
                SessionGroupId = "nodup-2",
                ExecutableName = "code.exe",
                DisplayName = "VS Code",
                Category = AppCategory.Productive,
                StartUtc = t0.AddMinutes(1),
                EndUtc = t0.AddMinutes(1).AddSeconds(20),
                LocalDate = localDate,
                LocalHour = t0.AddMinutes(1).ToLocalTime().Hour,
                ActiveSeconds = 20,
                EndReason = SessionEndReason.Shutdown
            }
        ]).Success);

        await using var engine = new UsageTrackingEngine(
            new StubForegroundMonitor(), new StubIdleDetector(), new StubSystemMonitor(),
            repo, settingsRepo, new Milestone1InsightsService());
        await engine.StartAsync();

        var todayRows = await repo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        var codeRow = Assert.Single(todayRows, r => r.ExecutableName == "code.exe");
        Assert.Equal(65, codeRow.TotalActiveSeconds);
        Assert.False(File.Exists(Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName)));
        Assert.Empty(Directory.GetDirectories(dbDir, "pending-sessions.gen.*"));

        await engine.StopAsync();
    }

    [Fact]
    public void Journal_LimitExceeded_ReturnsExplicitFailure_AndPreservesExistingValidJournal()
    {
        var dir = Path.Combine(_tempDir, "journal_limit");
        var journal = new SessionRecoveryJournal(dir, maxSegmentEntries: 2, maxTotalBytes: 2200);
        var t0 = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        var initial = new[]
        {
            new UsageSession
            {
                SessionGroupId = "initial-keep",
                ExecutableName = "notepad.exe",
                DisplayName = "Notepad",
                Category = AppCategory.Productive,
                StartUtc = t0,
                EndUtc = t0.AddSeconds(10),
                LocalDate = "2026-12-25",
                LocalHour = 10,
                ActiveSeconds = 10,
                EndReason = SessionEndReason.AppSwitched
            }
        };

        Assert.True(journal.TryWriteAtomicWithResult(initial).Success);

        var oversized = Enumerable.Range(0, 40)
            .Select(i => new UsageSession
            {
                SessionGroupId = $"oversized-{i}",
                ExecutableName = "chrome.exe",
                DisplayName = "Google Chrome",
                Category = AppCategory.Neutral,
                StartUtc = t0.AddSeconds(i * 10),
                EndUtc = t0.AddSeconds(i * 10 + 9),
                LocalDate = "2026-12-25",
                LocalHour = 10,
                ActiveSeconds = 9,
                EndReason = SessionEndReason.AppSwitched
            })
            .ToList();

        var overflowRes = journal.TryWriteAtomicWithResult(oversized);
        Assert.False(overflowRes.Success);
        Assert.True(overflowRes.LimitExceeded);
        Assert.False(string.IsNullOrWhiteSpace(overflowRes.ErrorMessage));

        var (preserved, _) = journal.LoadForRecovery();
        var single = Assert.Single(preserved);
        Assert.Equal("initial-keep", single.SessionGroupId);
    }

    [Fact]
    public async Task RuntimeFlushFailure_ImmediatelyJournalsToDisk_AndCleansUpAfterRecovery()
    {
        var dbDir = Path.Combine(_tempDir, "runtime_journal");
        var options = new DatabaseOptions(Path.Combine(dbDir, "db.sqlite"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var faultRepo = new FaultInjectingUsageRepository(innerRepo)
        {
            FailuresBeforeSuccess = 1,
            InjectedExceptionFactory = () => new FakeSqliteException(13, "simulated disk full during runtime flush")
        };

        var fg = new StubForegroundMonitor
        {
            Current = new ForegroundAppInfo(202, "code.exe", "VS Code", null, DateTimeOffset.UtcNow)
        };

        await using var engine = new UsageTrackingEngine(
            fg, new StubIdleDetector(), new StubSystemMonitor(), faultRepo, settingsRepo,
            new Milestone1InsightsService(), flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        await engine.StartAsync();
        await Task.Delay(1100);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(100);

        var failFlush = await engine.FlushPendingWithResultAsync();
        Assert.False(failFlush.IsSuccess);
        Assert.True(failFlush.JournaledToDisk);
        Assert.True(Directory.GetFiles(dbDir, "pending-sessions.journal*.json").Length >= 1);

        // Next flush recovers cleanly and clears the runtime journal.
        var okFlush = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.Persisted, okFlush.Status);
        Assert.Empty(Directory.GetFiles(dbDir, "pending-sessions.journal*.json"));
    }

    [Fact]
    public async Task DeleteAllUsageHistory_RemovesNumberedJournalSegmentsAndTemps()
    {
        var dbDir = Path.Combine(_tempDir, "delete_segments");
        var backupDir = Path.Combine(dbDir, "bak");
        var options = new DatabaseOptions(Path.Combine(dbDir, "mindtrack.db"), backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        await usageRepo.InitializeAsync();

        var genDir = Path.Combine(dbDir, "pending-sessions.gen.00000001");
        var stageDir = Path.Combine(dbDir, "pending-sessions.staging.00000002.abcd");
        Directory.CreateDirectory(genDir);
        Directory.CreateDirectory(stageDir);
        await File.WriteAllTextAsync(Path.Combine(dbDir, "pending-sessions.journal.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(dbDir, "pending-sessions.journal.prev.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(dbDir, ".pending-sessions.manifest.test.tmp"), "[]");
        await File.WriteAllTextAsync(Path.Combine(dbDir, "pending-sessions.journal.0001.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(dbDir, "pending-sessions.journal.0002.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(dbDir, "pending-sessions.journal.json.tmpabc"), "[]");
        await File.WriteAllTextAsync(Path.Combine(genDir, "seg-0000.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(stageDir, "seg-0000.json"), "[]");

        var res = await usageRepo.DeleteAllUsageHistoryWithResultAsync(deleteBackups: true, deleteLimits: true);
        Assert.True(res.Success);
        Assert.Empty(Directory.GetFiles(dbDir, "pending-sessions.journal*"));
        Assert.Empty(Directory.GetDirectories(dbDir, "pending-sessions.gen.*"));
        Assert.Empty(Directory.GetDirectories(dbDir, "pending-sessions.staging.*"));
    }

    [Fact]
    public async Task SqliteConnectionFactory_EnforcesFullSynchronousAndBusyTimeoutOnEveryOpenedConnection()
    {
        var dbDir = Path.Combine(_tempDir, "sqlite_full_sync");
        var options = new DatabaseOptions(Path.Combine(dbDir, "sync.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        await factory.ConfigureDatabaseWalAsync();

        static async Task<(long SyncMode, long BusyTimeout)> ReadPragmasAsync(SqliteConnection conn)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous; PRAGMA busy_timeout;";
            await using var r1 = await cmd.ExecuteReaderAsync();
            await r1.ReadAsync();
            var sync = r1.GetInt64(0);
            await r1.NextResultAsync();
            await r1.ReadAsync();
            var busy = r1.GetInt64(0);
            return (sync, busy);
        }

        // Open two concurrent connections (two distinct pool slots) and a subsequent reused pooled connection.
        await using (var conn1 = await factory.OpenConnectionAsync())
        await using (var conn2 = await factory.OpenConnectionAsync())
        {
            var p1 = await ReadPragmasAsync(conn1);
            var p2 = await ReadPragmasAsync(conn2);
            Assert.Equal((2L, 5000L), p1); // 2 == FULL
            Assert.Equal((2L, 5000L), p2);
        }

        await using (var conn3 = await factory.OpenConnectionAsync())
        {
            var p3 = await ReadPragmasAsync(conn3);
            Assert.Equal((2L, 5000L), p3);
        }
    }

    [Fact]
    public async Task DatabaseMigrator_RejectsNewerUnsupportedSchemaVersionSafely()
    {
        var dbDir = Path.Combine(_tempDir, "migrator_downgrade");
        var options = new DatabaseOptions(Path.Combine(dbDir, "downgrade.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);

        await using var conn = await factory.OpenConnectionAsync();
        await DatabaseMigrator.MigrateAsync(conn);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc) VALUES (99, '099_FutureVersion', '2026-12-31T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        }

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => DatabaseMigrator.MigrateAsync(conn));
        Assert.Contains("99", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Journal_ManifestWithPathTraversalOrUnexpectedSegmentName_IsRejectedAndQuarantined()
    {
        var dir = Path.Combine(_tempDir, "journal_path_validation");
        var journal = new SessionRecoveryJournal(dir);
        var entries = MakeSampleSessions("val", 2, new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero), 15);
        Assert.True(journal.TryWriteAtomicWithResult(entries).Success);

        var manifestPath = Path.Combine(dir, SessionRecoveryJournal.JournalFileName);
        var rawManifest = File.ReadAllText(manifestPath);
        var tampered = rawManifest.Replace("seg-0000.json", "../escaped.json", StringComparison.Ordinal);
        File.WriteAllText(manifestPath, tampered);

        var (recovered, preservedInvalid) = new SessionRecoveryJournal(dir).LoadForRecovery();
        Assert.Empty(recovered);
        Assert.True(preservedInvalid);
        Assert.False(File.Exists(manifestPath));
        Assert.NotEmpty(Directory.GetFiles(dir, "pending-sessions.corrupt.*.json"));
    }

    private static List<UsageSession> MakeSampleSessions(string prefix, int count, DateTimeOffset startUtc, int activeSeconds)
    {
        var localDate = startUtc.ToLocalTime().ToString("yyyy-MM-dd");
        var localHour = startUtc.ToLocalTime().Hour;
        return Enumerable.Range(0, count)
            .Select(i => new UsageSession
            {
                SessionGroupId = $"{prefix}-{i}",
                AppId = 1,
                ExecutableName = "code.exe",
                DisplayName = "VS Code",
                Category = AppCategory.Productive,
                StartUtc = startUtc.AddSeconds(i * 30),
                EndUtc = startUtc.AddSeconds(i * 30 + activeSeconds),
                LocalDate = localDate,
                LocalHour = localHour,
                ActiveSeconds = activeSeconds,
                IdleSeconds = 0,
                EndReason = SessionEndReason.AppSwitched
            })
            .ToList();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private sealed class FakeSqliteException : DbException
    {
        public FakeSqliteException(int sqliteErrorCode, string message) : base(message)
        {
            SqliteErrorCode = sqliteErrorCode;
        }

        public int SqliteErrorCode { get; }
    }

    private sealed class FaultInjectingUsageRepository : IUsageRepository
    {
        private readonly IUsageRepository _inner;
        private int _attemptCounter;

        public FaultInjectingUsageRepository(IUsageRepository inner) => _inner = inner;

        public int FailuresBeforeSuccess { get; set; }
        public Func<Exception> InjectedExceptionFactory { get; set; } = () => new InvalidOperationException("Simulated fault");

        public string? DatabaseDirectory => _inner.DatabaseDirectory;
        public string? RecoveryNotice => _inner.RecoveryNotice;
        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);
        public Task<AppRecord> UpsertApplicationAsync(string executableName, string displayName, string? executablePath, AppCategory defaultCategory, DateTimeOffset seenUtc, CancellationToken ct = default) =>
            _inner.UpsertApplicationAsync(executableName, displayName, executablePath, defaultCategory, seenUtc, ct);
        public Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default) =>
            _inner.UpdateApplicationCategoryAsync(appId, category, userAssigned, ct);
        public Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default) =>
            _inner.UpdateApplicationExclusionAsync(appId, isExcluded, ct);
        public Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default) =>
            _inner.GetAllApplicationsAsync(ct);

        public Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default)
        {
            _attemptCounter++;
            if (_attemptCounter <= FailuresBeforeSuccess)
                throw InjectedExceptionFactory();
            return _inner.PersistSessionsBatchAsync(sessions, ct);
        }

        public Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default) =>
            _inner.GetDailyUsageAsync(date, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) =>
            _inner.GetUsageRangeAsync(fromDate, toDate, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) =>
            _inner.GetApplicationDailyHistoryAsync(appId, fromDate, toDate, ct);
        public Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default) =>
            _inner.GetSessionsForDateAsync(date, ct);
        public Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default) =>
            _inner.GetHourlyActivityAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default) =>
            _inner.GetFocusSummaryAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) =>
            _inner.GetFocusSummaryRangeAsync(fromDate, toDate, ct);
        public Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default) =>
            _inner.CreateDatabaseBackupAsync(destinationDirectory, ct);
        public Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default) =>
            _inner.PurgeHistoryOlderThanAsync(cutoffDate, ct);
        public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default) =>
            _inner.DeleteAllUsageHistoryAsync(ct);
        public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default) =>
            _inner.GetDatabaseSizeBytesAsync(ct);
    }

    private sealed class StubForegroundMonitor : IForegroundMonitor
    {
        public ForegroundAppInfo? Current { get; set; }
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void RaiseChanged(ForegroundAppInfo? app)
        {
            Current = app;
            ForegroundChanged?.Invoke(this, app);
        }
    }

    private sealed class StubIdleDetector : IIdleDetector
    {
        public TimeSpan IdleSpan { get; set; } = TimeSpan.Zero;
        public TimeSpan GetTimeSinceLastInput() => IdleSpan;
        public bool IsIdle(TimeSpan threshold) => IdleSpan >= threshold;
    }

    private sealed class StubSystemMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
