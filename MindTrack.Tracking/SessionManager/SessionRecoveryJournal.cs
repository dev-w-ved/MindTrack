using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.SessionManager;

/// <summary>
/// Crash-safe, generation-based multi-segment JSON recovery journal for pending session slices.
/// Every write builds and flushes segments inside an isolated new generation staging directory,
/// validates segment size and SHA-256 integrity after promotion, preserves the previous valid
/// generation throughout manifest transition, and promotes a compact manifest atomically.
/// Abandoned generations are cleaned up only after confirming a valid active generation exists.
/// </summary>
internal sealed class SessionRecoveryJournal
{
    public const string JournalFileName = "pending-sessions.journal.json";
    private const string PrevManifestFileName = "pending-sessions.journal.prev.json";
    private const string GenerationDirPrefix = "pending-sessions.gen.";
    private const string StagingDirPrefix = "pending-sessions.staging.";
    private const string TempManifestPrefix = ".pending-sessions.manifest.";
    private const string LegacySegmentPrefix = "pending-sessions.journal.";
    private const string SegmentFilePrefix = "seg-";
    private const string JsonSuffix = ".json";

    public const int DefaultMaxSegmentEntries = 500;
    public const long DefaultMaxTotalJournalBytes = 10 * 1024 * 1024;
    private const long MaxSingleSegmentReadBytes = 4 * 1024 * 1024;
    private const int CurrentVersion = 2;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly object _sync = new();
    private readonly string _directory;
    private readonly string _primaryPath;
    private readonly string _prevManifestPath;
    private readonly int _maxSegmentEntries;
    private readonly long _maxTotalBytes;
    private readonly JournalTestHooks? _testHooks;

    public SessionRecoveryJournal(
        string directory,
        int maxSegmentEntries = DefaultMaxSegmentEntries,
        long maxTotalBytes = DefaultMaxTotalJournalBytes,
        JournalTestHooks? testHooks = null)
    {
        _directory = directory;
        _primaryPath = Path.Combine(directory, JournalFileName);
        _prevManifestPath = Path.Combine(directory, PrevManifestFileName);
        _maxSegmentEntries = Math.Max(1, maxSegmentEntries);
        _maxTotalBytes = Math.Max(1024, maxTotalBytes);
        _testHooks = testHooks;
    }

    public string JournalPath => _primaryPath;

    public bool Exists
    {
        get
        {
            lock (_sync)
            {
                return File.Exists(_primaryPath) ||
                       File.Exists(_prevManifestPath) ||
                       GetLegacyV1Files().Count > 0;
            }
        }
    }

    public bool TryWriteAtomic(IReadOnlyList<UsageSession> sessions) =>
        TryWriteAtomicWithResult(sessions).Success;

    public JournalWriteResult TryWriteAtomicWithResult(IReadOnlyList<UsageSession> sessions)
    {
        if (sessions.Count == 0)
            return new JournalWriteResult(false, 0, false, "No valid sessions to journal.");

        lock (_sync)
        {
            string? stagingDir = null;
            string? genDir = null;
            string? prevTmp = null;
            string? tmpManifestPath = null;
            var manifestPromoted = false;

            try
            {
                Directory.CreateDirectory(_directory);

                var committed = ResolveCommittedGeneration(preserveInvalid: true, cleanAbandonedIfValid: false);
                var merged = new Dictionary<(string GroupId, string LocalDate, int LocalHour), JournalEntry>();
                if (committed is not null)
                {
                    foreach (var entry in committed.Entries)
                    {
                        MergeEntry(merged, entry);
                    }
                }

                foreach (var s in sessions)
                {
                    if (string.IsNullOrWhiteSpace(s.SessionGroupId) || string.IsNullOrWhiteSpace(s.ExecutableName))
                        continue;
                    if (s.ActiveSeconds < 0 || s.IdleSeconds < 0 || (s.ActiveSeconds == 0 && s.IdleSeconds == 0 && !s.AllowMetricOverwrite))
                        continue;

                    MergeEntry(merged, JournalEntry.FromSession(s));
                }

                if (merged.Count == 0)
                    return new JournalWriteResult(false, 0, false, "No valid non-empty sessions to journal.");

                var orderedEntries = merged.Values
                    .OrderBy(e => e.StartUtc)
                    .ThenBy(e => e.SessionGroupId, StringComparer.Ordinal)
                    .ToList();

                var nextGenId = DetermineNextGenerationId(committed?.GenerationId ?? 0);
                var nowUtc = DateTimeOffset.UtcNow;

                var stagedPayloads = new List<PreparedSegment>();
                var segmentBytes = 0L;
                var chunkIndex = 0;

                for (var i = 0; i < orderedEntries.Count; i += _maxSegmentEntries)
                {
                    var count = Math.Min(_maxSegmentEntries, orderedEntries.Count - i);
                    var slice = orderedEntries.GetRange(i, count);
                    var segDoc = new JournalSegmentDocument(CurrentVersion, nextGenId, chunkIndex, nowUtc, slice);
                    var segJson = JsonSerializer.Serialize(segDoc, JsonOptions);
                    var utf8 = Encoding.UTF8.GetBytes(segJson);
                    var sha256 = Convert.ToHexString(SHA256.HashData(utf8));
                    segmentBytes += utf8.Length;

                    if (segmentBytes > _maxTotalBytes)
                    {
                        var (rejCount, rejActive) = ComputeRejectedDelta(orderedEntries, committed);
                        var msg = $"Recovery journal size limit ({_maxTotalBytes} bytes) exceeded while preparing {orderedEntries.Count} entries ({rejCount} newer slice(s) / {rejActive}s not durably journaled); previous generation preserved untouched.";
                        MindTrackLogger.Error("Tracking", "RecoveryJournal", msg);
                        return new JournalWriteResult(false, 0, LimitExceeded: true, msg, rejCount, rejActive);
                    }

                    var fileName = $"{SegmentFilePrefix}{chunkIndex:D4}{JsonSuffix}";
                    stagedPayloads.Add(new PreparedSegment(chunkIndex, fileName, utf8, slice.Count, sha256));
                    chunkIndex++;
                }

                var segmentDescriptors = stagedPayloads
                    .Select(s => new JournalSegmentDescriptor(s.Index, s.FileName, s.EntryCount, s.Bytes.Length, s.Sha256))
                    .ToList();
                var manifestDoc = new JournalManifestDocument(
                    CurrentVersion,
                    nextGenId,
                    nowUtc,
                    orderedEntries.Count,
                    stagedPayloads.Count,
                    segmentDescriptors);
                var manifestJson = JsonSerializer.Serialize(manifestDoc, JsonOptions);
                var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);

                if (segmentBytes + manifestBytes.Length > _maxTotalBytes)
                {
                    var (rejCount, rejActive) = ComputeRejectedDelta(orderedEntries, committed);
                    var msg = $"Recovery journal size limit ({_maxTotalBytes} bytes) exceeded while staging manifest for {orderedEntries.Count} entries ({rejCount} newer slice(s) / {rejActive}s not durably journaled); previous generation preserved untouched.";
                    MindTrackLogger.Error("Tracking", "RecoveryJournal", msg);
                    return new JournalWriteResult(false, 0, LimitExceeded: true, msg, rejCount, rejActive);
                }

                // Step 1: Write and flush every segment into isolated staging directory for nextGenId.
                stagingDir = Path.Combine(_directory, $"{StagingDirPrefix}{nextGenId:D8}.{Guid.NewGuid():N}");
                Directory.CreateDirectory(stagingDir);

                foreach (var seg in stagedPayloads)
                {
                    _testHooks?.BeforeSegmentWrite?.Invoke(seg.Index);
                    var segStagePath = Path.Combine(stagingDir, seg.FileName);
                    WriteAndFlushBytes(segStagePath, seg.Bytes, createNew: true);
                }

                // Validate every staged segment before promotion.
                foreach (var seg in stagedPayloads)
                {
                    var segStagePath = Path.Combine(stagingDir, seg.FileName);
                    ValidateSegmentFileOnDisk(segStagePath, nextGenId, seg.Index, seg.EntryCount, seg.Bytes.Length, seg.Sha256);
                }

                // Step 2: Promote staged segments into the dedicated generation directory.
                genDir = GetGenerationDirectory(nextGenId);
                TryDeleteDirectoryBestEffort(genDir);
                Directory.CreateDirectory(genDir);

                foreach (var seg in stagedPayloads)
                {
                    _testHooks?.BeforeSegmentPromote?.Invoke(seg.Index);
                    var src = Path.Combine(stagingDir, seg.FileName);
                    var dst = Path.Combine(genDir, seg.FileName);
                    File.Move(src, dst, overwrite: true);
                }

                TryDeleteDirectoryBestEffort(stagingDir);
                stagingDir = null;

                // Validate every promoted segment in genDir BEFORE creating/updating the active manifest.
                foreach (var seg in stagedPayloads)
                {
                    var finalSegPath = Path.Combine(genDir, seg.FileName);
                    ValidateSegmentFileOnDisk(finalSegPath, nextGenId, seg.Index, seg.EntryCount, seg.Bytes.Length, seg.Sha256);
                }

                // Step 3: Preserve previous valid manifest and write/validate temp manifest before atomic switch.
                if (committed is not null && !committed.FromPrevManifest && File.Exists(_primaryPath))
                {
                    prevTmp = Path.Combine(_directory, $"{TempManifestPrefix}prev.{Guid.NewGuid():N}.tmp");
                    var prevBytes = File.ReadAllBytes(_primaryPath);
                    WriteAndFlushBytes(prevTmp, prevBytes, createNew: true);
                    File.Move(prevTmp, _prevManifestPath, overwrite: true);
                    prevTmp = null;
                }

                tmpManifestPath = Path.Combine(_directory, $"{TempManifestPrefix}{nextGenId:D8}.{Guid.NewGuid():N}.tmp");
                WriteAndFlushBytes(tmpManifestPath, manifestBytes, createNew: true);

                // Validate staged manifest parses cleanly and points to validated segments.
                if (!TryValidateGenerationManifestFile(tmpManifestPath, out var stagedCheck, preserveCorrupt: false) ||
                    stagedCheck!.GenerationId != nextGenId)
                {
                    throw new InvalidDataException($"Staged recovery manifest verification failed for generation {nextGenId}.");
                }

                _testHooks?.BeforeManifestUpdate?.Invoke(nextGenId);
                File.Move(tmpManifestPath, _primaryPath, overwrite: true);
                tmpManifestPath = null;
                manifestPromoted = true;

                // Confirm newly activated generation on disk BEFORE removing previous generation or backup manifest.
                if (!TryValidateGenerationManifestFile(_primaryPath, out var confirmed, preserveCorrupt: false) ||
                    confirmed!.GenerationId != nextGenId)
                {
                    throw new InvalidDataException($"Post-commit confirmation failed for generation {nextGenId}.");
                }

                try
                {
                    if (File.Exists(_prevManifestPath))
                        File.Delete(_prevManifestPath);
                }
                catch (Exception ex)
                {
                    MindTrackLogger.Warning("Tracking", "RecoveryJournal", "Failed deleting superseded previous manifest.", ex);
                }

                CleanupAbandonedArtifactsExcluding(nextGenId);
                return new JournalWriteResult(true, orderedEntries.Count, LimitExceeded: false, ErrorMessage: null);
            }
            catch (Exception ex)
            {
                if (!manifestPromoted)
                {
                    TryDeleteFileBestEffort(prevTmp);
                    TryDeleteFileBestEffort(tmpManifestPath);
                    TryDeleteDirectoryBestEffort(stagingDir);
                    TryDeleteDirectoryBestEffort(genDir);
                }
                MindTrackLogger.Error("Tracking", "RecoveryJournal", "Failed writing generation-based recovery journal.", ex);
                return new JournalWriteResult(false, 0, LimitExceeded: false, ex.Message);
            }
        }
    }

    public (IReadOnlyList<JournalEntry> ValidEntries, bool PreservedInvalidCopy) LoadForRecovery()
    {
        lock (_sync)
        {
            var resolved = ResolveCommittedGeneration(preserveInvalid: true, cleanAbandonedIfValid: true);
            if (resolved is null)
                return (Array.Empty<JournalEntry>(), false);

            if (resolved.Entries.Count == 0 && !resolved.HasValidGeneration)
                return (Array.Empty<JournalEntry>(), resolved.PreservedInvalidCopy);

            var deduped = new Dictionary<(string GroupId, string LocalDate, int LocalHour), JournalEntry>();
            foreach (var entry in resolved.Entries)
            {
                MergeEntry(deduped, entry);
            }

            return (deduped.Values.OrderBy(e => e.StartUtc).ThenBy(e => e.SessionGroupId, StringComparer.Ordinal).ToList(),
                resolved.PreservedInvalidCopy);
        }
    }

    public void RemoveAfterConfirmedPersist() => _ = RemoveAfterConfirmedPersistWithResult();

    public JournalCleanupResult RemoveAfterConfirmedPersistWithResult()
    {
        lock (_sync)
        {
            if (!Directory.Exists(_directory))
                return new JournalCleanupResult(true, Array.Empty<string>());

            var failed = new List<string>();
            TryDeleteFileTracked(_primaryPath, failed);
            TryDeleteFileTracked(_prevManifestPath, failed);

            foreach (var tmpManifest in Directory.GetFiles(_directory, $"{TempManifestPrefix}*"))
                TryDeleteFileTracked(tmpManifest, failed);

            foreach (var legacyFile in GetLegacyV1Files())
                TryDeleteFileTracked(legacyFile, failed);

            foreach (var genDir in Directory.GetDirectories(_directory, $"{GenerationDirPrefix}*"))
                TryDeleteDirectoryTracked(genDir, failed);

            foreach (var stageDir in Directory.GetDirectories(_directory, $"{StagingDirPrefix}*"))
                TryDeleteDirectoryTracked(stageDir, failed);

            if (failed.Count > 0)
            {
                MindTrackLogger.Warning("Tracking", "RecoveryJournal", $"Confirmed journal cleanup left {failed.Count} locked artifact(s) for later reconciliation.");
            }
            return new JournalCleanupResult(failed.Count == 0, failed);
        }
    }

    public JournalCleanupResult ReconcileStaleGenerations()
    {
        lock (_sync)
        {
            if (!Directory.Exists(_directory))
                return new JournalCleanupResult(true, Array.Empty<string>());

            if (File.Exists(_primaryPath) && TryValidateGenerationManifestFile(_primaryPath, out var validV2, preserveCorrupt: false) && validV2 is not null)
            {
                var failed = new List<string>();
                CleanupAbandonedArtifactsExcluding(validV2.GenerationId, failed);
                return new JournalCleanupResult(failed.Count == 0, failed);
            }

            if (!File.Exists(_primaryPath) && !File.Exists(_prevManifestPath) && GetLegacyV1Files().Count == 0)
            {
                // No committed generation exists on disk; leave any unreferenced/uncommitted folders unless explicitly removed.
                return new JournalCleanupResult(true, Array.Empty<string>());
            }

            return new JournalCleanupResult(false, new[] { _primaryPath });
        }
    }

    private ResolvedGeneration? ResolveCommittedGeneration(bool preserveInvalid, bool cleanAbandonedIfValid)
    {
        if (!Directory.Exists(_directory))
            return null;

        var preservedInvalid = false;

        if (File.Exists(_primaryPath))
        {
            if (TryValidateGenerationManifestFile(_primaryPath, out var validV2, preserveCorrupt: false) &&
                validV2 is not null)
            {
                if (cleanAbandonedIfValid)
                {
                    TryDeleteFileBestEffort(_prevManifestPath);
                    CleanupAbandonedArtifactsExcluding(validV2.GenerationId);
                }
                return validV2 with { PreservedInvalidCopy = preservedInvalid };
            }

            if (TryLoadLegacyV1(preserveInvalid, out var legacyEntries, out var legacyInvalid))
            {
                preservedInvalid |= legacyInvalid;
                return new ResolvedGeneration(
                    GenerationId: 0,
                    Entries: legacyEntries,
                    HasValidGeneration: true,
                    FromPrevManifest: false,
                    PreservedInvalidCopy: preservedInvalid);
            }

            if (preserveInvalid)
            {
                PreserveCorruptFile(_primaryPath);
                preservedInvalid = true;
            }
        }

        if (File.Exists(_prevManifestPath))
        {
            if (TryValidateGenerationManifestFile(_prevManifestPath, out var prevValid, preserveCorrupt: false))
            {
                var recoveredPrev = prevValid! with
                {
                    FromPrevManifest = true,
                    PreservedInvalidCopy = preservedInvalid
                };

                if (cleanAbandonedIfValid)
                    CleanupAbandonedArtifactsExcluding(recoveredPrev.GenerationId);

                return recoveredPrev;
            }

            if (preserveInvalid)
            {
                PreserveCorruptFile(_prevManifestPath);
                preservedInvalid = true;
            }
        }

        var remainingLegacy = GetLegacyV1Files();
        if (remainingLegacy.Count > 0 && TryLoadLegacyV1(preserveInvalid, out var fallbackLegacyEntries, out var fallbackInvalid))
        {
            preservedInvalid |= fallbackInvalid;
            return new ResolvedGeneration(
                GenerationId: 0,
                Entries: fallbackLegacyEntries,
                HasValidGeneration: fallbackLegacyEntries.Count > 0,
                FromPrevManifest: false,
                PreservedInvalidCopy: preservedInvalid);
        }

        return preservedInvalid
            ? new ResolvedGeneration(0, Array.Empty<JournalEntry>(), false, false, true)
            : null;
    }

    private bool TryValidateGenerationManifestFile(string manifestPath, out ResolvedGeneration? resolved, bool preserveCorrupt)
    {
        resolved = null;
        try
        {
            var info = new FileInfo(manifestPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxSingleSegmentReadBytes)
                return false;

            var raw = File.ReadAllText(manifestPath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<JournalManifestDocument>(raw, JsonOptions);
            if (doc is null || doc.Version != CurrentVersion || doc.GenerationId <= 0 || doc.Segments is null ||
                doc.SegmentCount <= 0 || doc.Segments.Count != doc.SegmentCount)
            {
                return false;
            }

            var genDir = GetGenerationDirectory(doc.GenerationId);
            if (!Directory.Exists(genDir))
                return false;

            var canonicalGenDir = Path.GetFullPath(genDir);
            if (!canonicalGenDir.EndsWith(Path.DirectorySeparatorChar))
                canonicalGenDir += Path.DirectorySeparatorChar;

            var allEntries = new List<JournalEntry>();
            for (var i = 0; i < doc.Segments.Count; i++)
            {
                var segMeta = doc.Segments[i];
                var expectedFileName = $"{SegmentFilePrefix}{i:D4}{JsonSuffix}";
                if (segMeta.Index != i ||
                    string.IsNullOrWhiteSpace(segMeta.FileName) ||
                    !string.Equals(segMeta.FileName, expectedFileName, StringComparison.Ordinal) ||
                    segMeta.FileName.Contains('/') ||
                    segMeta.FileName.Contains('\\') ||
                    segMeta.FileName.Contains("..", StringComparison.Ordinal))
                {
                    MindTrackLogger.Warning("Tracking", "RecoveryJournal", $"Rejected unexpected recovery segment filename '{segMeta.FileName}'.");
                    return false;
                }

                var segPath = Path.GetFullPath(Path.Combine(genDir, segMeta.FileName));
                if (!segPath.StartsWith(canonicalGenDir, StringComparison.OrdinalIgnoreCase))
                {
                    MindTrackLogger.Warning("Tracking", "RecoveryJournal", $"Rejected escaping recovery segment path '{segMeta.FileName}'.");
                    return false;
                }

                var segEntries = ValidateSegmentFileOnDisk(
                    segPath,
                    doc.GenerationId,
                    segMeta.Index,
                    segMeta.EntryCount,
                    segMeta.ByteLength,
                    segMeta.Sha256);
                allEntries.AddRange(segEntries);
            }

            if (allEntries.Count != doc.TotalEntries)
                return false;

            resolved = new ResolvedGeneration(doc.GenerationId, allEntries, true, false, false);
            return true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "RecoveryJournal", $"Recovery manifest '{Path.GetFileName(manifestPath)}' failed validation: {ex.Message}");
            if (preserveCorrupt)
                PreserveCorruptFile(manifestPath);
            return false;
        }
    }

    private static IReadOnlyList<JournalEntry> ValidateSegmentFileOnDisk(
        string segmentPath,
        long expectedGenId,
        int expectedIndex,
        int expectedEntryCount,
        int expectedByteLength,
        string expectedSha256)
    {
        var info = new FileInfo(segmentPath);
        if (!info.Exists || info.Length != expectedByteLength || info.Length == 0 || info.Length > MaxSingleSegmentReadBytes)
            throw new InvalidDataException($"Segment '{Path.GetFileName(segmentPath)}' size check failed (actual={(info.Exists ? info.Length : -1)}, expected={expectedByteLength}).");

        var bytes = File.ReadAllBytes(segmentPath);
        if (bytes.Length != expectedByteLength)
            throw new InvalidDataException($"Segment '{Path.GetFileName(segmentPath)}' read byte count mismatch.");

        var actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Segment '{Path.GetFileName(segmentPath)}' SHA-256 mismatch.");

        var doc = JsonSerializer.Deserialize<JournalSegmentDocument>(bytes, JsonOptions);
        if (doc is null || doc.Version != CurrentVersion || doc.GenerationId != expectedGenId ||
            doc.SegmentIndex != expectedIndex || doc.Entries is null || doc.Entries.Count != expectedEntryCount)
        {
            throw new InvalidDataException($"Segment '{Path.GetFileName(segmentPath)}' header or entry count mismatch.");
        }

        foreach (var entry in doc.Entries)
        {
            if (!IsValidEntry(entry))
                throw new InvalidDataException($"Segment '{Path.GetFileName(segmentPath)}' contains an invalid entry.");
        }

        return doc.Entries;
    }

    private bool TryLoadLegacyV1(bool preserveInvalid, out IReadOnlyList<JournalEntry> validEntries, out bool preservedInvalid)
    {
        validEntries = Array.Empty<JournalEntry>();
        preservedInvalid = false;

        var legacyFiles = GetLegacyV1Files();
        if (legacyFiles.Count == 0)
            return false;

        var deduped = new Dictionary<(string GroupId, string LocalDate, int LocalHour), JournalEntry>();
        var parsedAnyV1 = false;

        foreach (var file in legacyFiles)
        {
            var (entries, invalid, isV1Doc) = ReadLegacyV1File(file, preserveInvalid);
            if (isV1Doc)
                parsedAnyV1 = true;
            if (invalid)
                preservedInvalid = true;
            foreach (var entry in entries)
                MergeEntry(deduped, entry);
        }

        validEntries = deduped.Values.OrderBy(e => e.StartUtc).ToList();
        return parsedAnyV1 || validEntries.Count > 0;
    }

    private (IReadOnlyList<JournalEntry> ValidEntries, bool PreservedInvalidCopy, bool WasV1Document) ReadLegacyV1File(string filePath, bool preserveCorruptCopy)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxSingleSegmentReadBytes)
            {
                if (preserveCorruptCopy && info.Exists)
                    PreserveCorruptFile(filePath);
                return (Array.Empty<JournalEntry>(), info.Exists, false);
            }

            var raw = File.ReadAllText(filePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<LegacyV1Document>(raw, JsonOptions);
            if (doc is null || doc.Version != 1 || doc.Entries is null)
                return (Array.Empty<JournalEntry>(), false, false);

            var deduped = new Dictionary<(string GroupId, string LocalDate, int LocalHour), JournalEntry>();
            var sawInvalid = false;
            foreach (var entry in doc.Entries)
            {
                if (!IsValidEntry(entry))
                {
                    sawInvalid = true;
                    continue;
                }
                MergeEntry(deduped, entry);
            }

            if (sawInvalid && preserveCorruptCopy)
            {
                if (deduped.Count == 0)
                    PreserveCorruptFile(filePath);
                else
                    PreserveCorruptCopyOnly(filePath);
            }

            return (deduped.Values.ToList(), sawInvalid, true);
        }
        catch
        {
            return (Array.Empty<JournalEntry>(), false, false);
        }
    }

    private IReadOnlyList<string> GetLegacyV1Files()
    {
        if (!Directory.Exists(_directory))
            return Array.Empty<string>();

        var files = new List<string>();
        foreach (var path in Directory.GetFiles(_directory, $"{LegacySegmentPrefix}*{JsonSuffix}")
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (string.Equals(name, JournalFileName, StringComparison.OrdinalIgnoreCase))
            {
                if (IsLegacyV1ManifestFile(path))
                    files.Add(path);
                continue;
            }

            if (string.Equals(name, PrevManifestFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            var mid = name.Substring(LegacySegmentPrefix.Length, name.Length - LegacySegmentPrefix.Length - JsonSuffix.Length);
            if (mid.Length > 0 && mid.All(char.IsDigit))
                files.Add(path);
        }

        return files;
    }

    private static bool IsLegacyV1ManifestFile(string path)
    {
        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<LegacyV1Document>(raw, JsonOptions);
            return doc is { Version: 1, Entries: not null };
        }
        catch
        {
            return false;
        }
    }

    private long DetermineNextGenerationId(long committedGenerationId)
    {
        var maxSeen = committedGenerationId;
        if (!Directory.Exists(_directory))
            return maxSeen + 1;

        foreach (var dir in Directory.GetDirectories(_directory, $"{GenerationDirPrefix}*"))
        {
            var name = Path.GetFileName(dir);
            if (long.TryParse(name.AsSpan(GenerationDirPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > maxSeen)
            {
                maxSeen = parsed;
            }
        }

        foreach (var dir in Directory.GetDirectories(_directory, $"{StagingDirPrefix}*"))
        {
            var suffix = Path.GetFileName(dir).Substring(StagingDirPrefix.Length);
            var dotIdx = suffix.IndexOf('.');
            var numPart = dotIdx > 0 ? suffix[..dotIdx] : suffix;
            if (long.TryParse(numPart, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > maxSeen)
            {
                maxSeen = parsed;
            }
        }

        return maxSeen + 1;
    }

    private void CleanupAbandonedArtifactsExcluding(long activeGenerationId, List<string>? failed = null)
    {
        if (!Directory.Exists(_directory))
            return;

        foreach (var tmpManifest in Directory.GetFiles(_directory, $"{TempManifestPrefix}*"))
            TryDeleteFileTracked(tmpManifest, failed);

        var activeGenDirName = activeGenerationId > 0
            ? $"{GenerationDirPrefix}{activeGenerationId:D8}"
            : null;

        foreach (var dir in Directory.GetDirectories(_directory, $"{GenerationDirPrefix}*"))
        {
            var name = Path.GetFileName(dir);
            if (activeGenDirName is not null && string.Equals(name, activeGenDirName, StringComparison.OrdinalIgnoreCase))
                continue;

            TryDeleteDirectoryTracked(dir, failed);
        }

        foreach (var stageDir in Directory.GetDirectories(_directory, $"{StagingDirPrefix}*"))
            TryDeleteDirectoryTracked(stageDir, failed);

        foreach (var legacyFile in GetLegacyV1Files())
        {
            if (!string.Equals(Path.GetFullPath(legacyFile), Path.GetFullPath(_primaryPath), StringComparison.OrdinalIgnoreCase))
                TryDeleteFileTracked(legacyFile, failed);
        }
    }

    private string GetGenerationDirectory(long generationId) =>
        Path.Combine(_directory, $"{GenerationDirPrefix}{generationId:D8}");

    private static void WriteAndFlushBytes(string path, byte[] bytes, bool createNew)
    {
        using var fs = new FileStream(
            path,
            createNew ? FileMode.CreateNew : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            8192,
            FileOptions.WriteThrough);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private static void TryDeleteFileBestEffort(string? path) => TryDeleteFileTracked(path, failed: null);

    private static void TryDeleteDirectoryBestEffort(string? dirPath) => TryDeleteDirectoryTracked(dirPath, failed: null);

    private static void TryDeleteFileTracked(string? path, List<string>? failed)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            failed?.Add(path);
            MindTrackLogger.Warning("Tracking", "RecoveryJournal", $"Failed deleting journal file '{Path.GetFileName(path)}'.", ex);
        }
    }

    private static void TryDeleteDirectoryTracked(string? dirPath, List<string>? failed)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return;
        try
        {
            if (Directory.Exists(dirPath))
                Directory.Delete(dirPath, recursive: true);
        }
        catch (Exception ex)
        {
            failed?.Add(dirPath);
            MindTrackLogger.Warning("Tracking", "RecoveryJournal", $"Failed deleting journal directory '{Path.GetFileName(dirPath)}'.", ex);
        }
    }

    private void PreserveCorruptFile(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
                return;
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var corruptPath = Path.Combine(_directory, $"pending-sessions.corrupt.{stamp}.{Guid.NewGuid().ToString("N")[..4]}.json");
            File.Move(sourcePath, corruptPath, overwrite: true);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "RecoveryJournal", "Could not preserve corrupt recovery journal.", ex);
        }
    }

    private void PreserveCorruptCopyOnly(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
                return;
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var corruptPath = Path.Combine(_directory, $"pending-sessions.corrupt.{stamp}.{Guid.NewGuid().ToString("N")[..4]}.json");
            File.Copy(sourcePath, corruptPath, overwrite: true);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "RecoveryJournal", "Could not snapshot partially corrupt recovery journal.", ex);
        }
    }

    private static bool IsValidEntry(JournalEntry? entry)
    {
        if (entry is null)
            return false;
        if (string.IsNullOrWhiteSpace(entry.SessionGroupId) || entry.SessionGroupId.Length > 64)
            return false;
        if (string.IsNullOrWhiteSpace(entry.ExecutableName) || entry.ExecutableName.Length > 260)
            return false;
        if (!DateOnly.TryParseExact(entry.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        if (entry.LocalHour is < 0 or > 23)
            return false;
        if (entry.ActiveSeconds < 0 || entry.IdleSeconds < 0 || entry.ActiveSeconds > 86400 || entry.IdleSeconds > 86400)
            return false;
        if (entry.EndUtc < entry.StartUtc)
            return false;
        return true;
    }

    private static void MergeEntry(
        Dictionary<(string GroupId, string LocalDate, int LocalHour), JournalEntry> map,
        JournalEntry entry)
    {
        var key = (entry.SessionGroupId, entry.LocalDate, entry.LocalHour);
        if (!map.TryGetValue(key, out var existing))
        {
            map[key] = entry;
            return;
        }

        map[key] = existing with
        {
            EndUtc = entry.EndUtc > existing.EndUtc ? entry.EndUtc : existing.EndUtc,
            ActiveSeconds = entry.AllowMetricOverwrite ? entry.ActiveSeconds : Math.Max(existing.ActiveSeconds, entry.ActiveSeconds),
            IdleSeconds = entry.AllowMetricOverwrite ? entry.IdleSeconds : Math.Max(existing.IdleSeconds, entry.IdleSeconds),
            EndReason = entry.EndReason,
            AllowMetricOverwrite = existing.AllowMetricOverwrite || entry.AllowMetricOverwrite
        };
    }

    private sealed record PreparedSegment(
        int Index,
        string FileName,
        byte[] Bytes,
        int EntryCount,
        string Sha256);

    private sealed record ResolvedGeneration(
        long GenerationId,
        IReadOnlyList<JournalEntry> Entries,
        bool HasValidGeneration,
        bool FromPrevManifest,
        bool PreservedInvalidCopy);

    internal sealed class JournalTestHooks
    {
        public Action<int>? BeforeSegmentWrite { get; set; }
        public Action<int>? BeforeSegmentPromote { get; set; }
        public Action<long>? BeforeManifestUpdate { get; set; }
    }

    internal sealed record JournalCleanupResult(
        bool Success,
        IReadOnlyList<string> FailedPaths);

    public static string ComputeCanonicalContentSignature(IReadOnlyList<UsageSession> sessions)
    {
        if (sessions.Count == 0)
            return "EMPTY";

        var canonical = sessions
            .Select(JournalEntry.FromSession)
            .OrderBy(e => e.SessionGroupId, StringComparer.Ordinal)
            .ThenBy(e => e.LocalDate, StringComparer.Ordinal)
            .ThenBy(e => e.LocalHour)
            .ThenBy(e => e.ExecutableName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.StartUtc.UtcTicks)
            .ThenBy(e => e.EndUtc.UtcTicks)
            .ToList();

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(canonical, JsonOptions);
        var hash = SHA256.HashData(jsonBytes);
        return Convert.ToHexString(hash);
    }

    private static (int RejectedSlices, long RejectedActiveSeconds) ComputeRejectedDelta(
        IReadOnlyList<JournalEntry> orderedEntries,
        ResolvedGeneration? committed)
    {
        var committedMap = new Dictionary<(string GroupId, string LocalDate, int LocalHour), int>();
        if (committed is not null)
        {
            foreach (var c in committed.Entries)
                committedMap[(c.SessionGroupId, c.LocalDate, c.LocalHour)] = c.ActiveSeconds;
        }

        var rejectedSlices = 0;
        long rejectedActive = 0;
        foreach (var e in orderedEntries)
        {
            var key = (e.SessionGroupId, e.LocalDate, e.LocalHour);
            if (!committedMap.TryGetValue(key, out var priorActive))
            {
                rejectedSlices++;
                rejectedActive += Math.Max(0, e.ActiveSeconds);
            }
            else if (e.ActiveSeconds > priorActive)
            {
                rejectedSlices++;
                rejectedActive += e.ActiveSeconds - priorActive;
            }
        }

        if (rejectedSlices == 0 && orderedEntries.Count > 0)
        {
            rejectedSlices = orderedEntries.Count;
            rejectedActive = orderedEntries.Sum(e => (long)Math.Max(0, e.ActiveSeconds));
        }

        return (rejectedSlices, rejectedActive);
    }

    internal sealed record JournalWriteResult(
        bool Success,
        int SavedEntries,
        bool LimitExceeded,
        string? ErrorMessage,
        int RejectedSlices = 0,
        long RejectedActiveSeconds = 0);

    internal sealed record JournalSegmentDescriptor(
        int Index,
        string FileName,
        int EntryCount,
        int ByteLength,
        string Sha256);

    internal sealed record JournalManifestDocument(
        int Version,
        long GenerationId,
        DateTimeOffset CreatedUtc,
        int TotalEntries,
        int SegmentCount,
        List<JournalSegmentDescriptor> Segments);

    internal sealed record JournalSegmentDocument(
        int Version,
        long GenerationId,
        int SegmentIndex,
        DateTimeOffset CreatedUtc,
        List<JournalEntry> Entries);

    private sealed record LegacyV1Document(
        int Version,
        DateTimeOffset CreatedUtc,
        List<JournalEntry>? Entries);

    internal sealed record JournalEntry(
        string SessionGroupId,
        string ExecutableName,
        string DisplayName,
        string? ExecutablePath,
        AppCategory Category,
        DateTimeOffset StartUtc,
        DateTimeOffset EndUtc,
        string LocalDate,
        int LocalHour,
        int ActiveSeconds,
        int IdleSeconds,
        SessionEndReason EndReason,
        bool AllowMetricOverwrite,
        string? PackageFamilyName = null,
        string? IdentityKey = null)
    {
        public static JournalEntry FromSession(UsageSession s) => new(
            s.SessionGroupId,
            s.ExecutableName,
            string.IsNullOrWhiteSpace(s.DisplayName) ? s.ExecutableName : s.DisplayName,
            s.ExecutablePath,
            s.Category,
            s.StartUtc,
            s.EndUtc,
            s.LocalDate,
            s.LocalHour,
            s.ActiveSeconds,
            s.IdleSeconds,
            s.EndReason,
            s.AllowMetricOverwrite,
            s.PackageFamilyName,
            s.IdentityKey);
    }
}
