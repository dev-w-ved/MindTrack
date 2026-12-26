using System.Diagnostics;
using System.Globalization;
using MindTrack.Core.Models;

namespace MindTrack.Tracking.SessionManager;

public enum GapClassification
{
    None = 0,
    NormalElapsed = 1,
    SchedulingDelay = 2,
    ConfirmedSuspension = 3,
    ConfirmedIdle = 4,
    UnknownGap = 5
}

/// <summary>
/// Deterministic state & time-slice engine that accounts for active vs idle durations,
/// splits sessions cleanly across clock hours and midnight boundaries, supports monotonic duration clocks,
/// distinguishes scheduling delays from system suspension, and prevents anomalous sleep-gap durations.
/// </summary>
public sealed class SessionTimeAccumulator
{
    public static readonly TimeSpan DefaultMaxStepGap = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan NormalTickBudget = TimeSpan.FromSeconds(15);

    private readonly object _sync = new();
    private readonly TimeZoneInfo? _explicitTimeZone;
    private readonly TimeSpan _maxStepGap;
    private readonly List<BufferedSlice> _pendingSlices = [];

    private BufferedSlice? _currentSlice;
    private AppRecord? _currentApp;
    private string? _currentGroupId;
    private DateTimeOffset? _lastTickUtc;
    private long? _lastMonotonicTicks;
    private TrackingState _state = TrackingState.Stopped;
    private TimeSpan _residualActiveSpan;
    private TimeSpan _residualIdleSpan;
    private TimeSpan _unattributedGapDuration;
    private GapClassification _lastGapClassification = GapClassification.None;

    public SessionTimeAccumulator(TimeZoneInfo? timeZone = null, TimeSpan? maxStepGap = null)
    {
        _explicitTimeZone = timeZone;
        _maxStepGap = maxStepGap ?? DefaultMaxStepGap;
    }

    private TimeZoneInfo CurrentTimeZone => _explicitTimeZone ?? TimeZoneInfo.Local;

    public TrackingState State
    {
        get { lock (_sync) return _state; }
    }

    public AppRecord? CurrentApp
    {
        get { lock (_sync) return _currentApp; }
    }

    public GapClassification LastGapClassification
    {
        get { lock (_sync) return _lastGapClassification; }
    }

    public long UnattributedGapSeconds
    {
        get { lock (_sync) return (long)Math.Floor(_unattributedGapDuration.TotalSeconds); }
    }

    public void AdvanceTo(
        DateTimeOffset nowUtc,
        TrackingState targetState,
        AppRecord? foregroundApp)
    {
        lock (_sync)
        {
            if (_lastTickUtc is null)
            {
                _lastTickUtc = nowUtc;
                _state = targetState;
                if (IsCountingState(targetState) && foregroundApp is not null)
                {
                    StartNewGroup(foregroundApp, nowUtc);
                }
                return;
            }

            var prevUtc = _lastTickUtc.Value;
            if (nowUtc <= prevUtc)
            {
                return;
            }

            var rawDelta = nowUtc - prevUtc;
            var effectiveEndUtc = rawDelta > _maxStepGap ? prevUtc + _maxStepGap : nowUtc;
            RecordGapMetrics(rawDelta, _state);

            if (effectiveEndUtc > prevUtc && _currentApp is not null && IsCountingState(_state))
            {
                AccumulateInterval(prevUtc, effectiveEndUtc, _state == TrackingState.Active);
            }

            _lastTickUtc = nowUtc;
            ApplyStateTransition(nowUtc, targetState, foregroundApp);
        }
    }

    /// <summary>
    /// Advances usage accounting using monotonic Stopwatch ticks for duration (immune to NTP/manual clock shifts)
    /// and wall-clock UTC for local calendar hour/day reporting.
    /// </summary>
    public void AdvanceMonotonic(
        DateTimeOffset wallNowUtc,
        long monotonicTicks,
        TrackingState targetState,
        AppRecord? foregroundApp)
    {
        lock (_sync)
        {
            if (_lastMonotonicTicks is null)
            {
                _lastMonotonicTicks = monotonicTicks;
                _lastTickUtc = wallNowUtc;
                _state = targetState;
                if (IsCountingState(targetState) && foregroundApp is not null)
                {
                    StartNewGroup(foregroundApp, wallNowUtc);
                }
                return;
            }

            var elapsed = Stopwatch.GetElapsedTime(_lastMonotonicTicks.Value, monotonicTicks);
            _lastMonotonicTicks = monotonicTicks;
            _lastTickUtc = wallNowUtc;

            if (elapsed > TimeSpan.Zero)
            {
                RecordGapMetrics(elapsed, _state);
            }

            if (elapsed > TimeSpan.Zero && _currentApp is not null && IsCountingState(_state))
            {
                var clamped = elapsed > _maxStepGap ? _maxStepGap : elapsed;
                var segStartUtc = wallNowUtc - clamped;
                AccumulateInterval(segStartUtc, wallNowUtc, _state == TrackingState.Active);
            }

            ApplyStateTransition(wallNowUtc, targetState, foregroundApp);
        }
    }

    public void ResetMonotonicAnchor(DateTimeOffset wallNowUtc, long monotonicTicks)
    {
        lock (_sync)
        {
            _lastTickUtc = wallNowUtc;
            _lastMonotonicTicks = monotonicTicks;
            _lastGapClassification = GapClassification.ConfirmedSuspension;
        }
    }

    public void ResetAll()
    {
        lock (_sync)
        {
            _pendingSlices.Clear();
            _currentSlice = null;
            _currentApp = null;
            _currentGroupId = null;
            _lastTickUtc = null;
            _lastMonotonicTicks = null;
            _residualActiveSpan = TimeSpan.Zero;
            _residualIdleSpan = TimeSpan.Zero;
            _unattributedGapDuration = TimeSpan.Zero;
            _lastGapClassification = GapClassification.None;
        }
    }

    private void RecordGapMetrics(TimeSpan elapsed, TrackingState priorState)
    {
        if (priorState == TrackingState.Suspended)
        {
            _lastGapClassification = GapClassification.ConfirmedSuspension;
            return;
        }

        if (elapsed > _maxStepGap)
        {
            _lastGapClassification = GapClassification.UnknownGap;
            _unattributedGapDuration += elapsed - _maxStepGap;
        }
        else if (priorState == TrackingState.Idle)
        {
            _lastGapClassification = GapClassification.ConfirmedIdle;
        }
        else if (elapsed > NormalTickBudget)
        {
            _lastGapClassification = GapClassification.SchedulingDelay;
        }
        else
        {
            _lastGapClassification = GapClassification.NormalElapsed;
        }
    }

    public void ForceCloseCurrent(DateTimeOffset nowUtc, SessionEndReason reason)
    {
        lock (_sync)
        {
            if (_lastTickUtc is not null && nowUtc > _lastTickUtc.Value && _currentApp is not null && IsCountingState(_state))
            {
                var delta = nowUtc - _lastTickUtc.Value;
                var effectiveEnd = delta > _maxStepGap ? _lastTickUtc.Value + _maxStepGap : nowUtc;
                AccumulateInterval(_lastTickUtc.Value, effectiveEnd, _state == TrackingState.Active);
            }

            _lastTickUtc = nowUtc;
            _lastMonotonicTicks = null;
            CloseCurrentSlice(reason);
            _currentGroupId = null;
        }
    }

    /// <summary>
    /// Closes the current active session using monotonic Stopwatch ticks so wall-clock jumps right before shutdown
    /// never inflate or discard the final segment duration.
    /// </summary>
    public void ForceCloseCurrent(DateTimeOffset wallNowUtc, long monotonicTicks, SessionEndReason reason)
    {
        lock (_sync)
        {
            if (_lastMonotonicTicks is not null && _currentApp is not null && IsCountingState(_state))
            {
                var elapsed = Stopwatch.GetElapsedTime(_lastMonotonicTicks.Value, monotonicTicks);
                if (elapsed > TimeSpan.Zero)
                {
                    var clamped = elapsed > _maxStepGap ? _maxStepGap : elapsed;
                    var segStartUtc = wallNowUtc - clamped;
                    AccumulateInterval(segStartUtc, wallNowUtc, _state == TrackingState.Active);
                }
            }
            else if (_lastTickUtc is not null && wallNowUtc > _lastTickUtc.Value && _currentApp is not null && IsCountingState(_state))
            {
                var delta = wallNowUtc - _lastTickUtc.Value;
                var effectiveEnd = delta > _maxStepGap ? _lastTickUtc.Value + _maxStepGap : wallNowUtc;
                AccumulateInterval(_lastTickUtc.Value, effectiveEnd, _state == TrackingState.Active);
            }

            _lastTickUtc = wallNowUtc;
            _lastMonotonicTicks = null;
            CloseCurrentSlice(reason);
            _currentGroupId = null;
        }
    }

    private void ApplyStateTransition(DateTimeOffset nowUtc, TrackingState targetState, AppRecord? foregroundApp)
    {
        var appChanged = !AppsEqual(_currentApp, foregroundApp);
        var enteringBlockedState = !IsCountingState(targetState);

        if (enteringBlockedState || foregroundApp is null)
        {
            CloseCurrentSlice(MapEndReason(targetState));
            _currentApp = foregroundApp;
            _currentGroupId = null;
            _state = targetState;
            return;
        }

        if (appChanged || _currentGroupId is null)
        {
            CloseCurrentSlice(SessionEndReason.AppSwitched);
            StartNewGroup(foregroundApp, nowUtc);
        }

        _state = targetState;
    }

    public IReadOnlyList<PendingCommitItem> SnapshotForFlush()
    {
        lock (_sync)
        {
            var items = new List<PendingCommitItem>();

            foreach (var slice in _pendingSlices)
            {
                if (slice.NeedsFlush)
                {
                    items.Add(new PendingCommitItem(slice, slice.ToSessionSnapshot(), slice.IsClosed));
                }
            }

            if (_currentSlice is not null && _currentSlice.NeedsFlush)
            {
                items.Add(new PendingCommitItem(_currentSlice, _currentSlice.ToSessionSnapshot(), _currentSlice.IsClosed));
            }

            return items;
        }
    }

    /// <summary>
    /// Non-destructively captures all unflushed slices plus any live in-progress active/idle tail up to
    /// <paramref name="monotonicTicks"/> as closed Shutdown recovery snapshots. Used when clean _stateLock
    /// closure cannot be guaranteed or when DB persistence fails/times out.
    /// </summary>
    public IReadOnlyList<UsageSession> SnapshotAllPendingIncludingLiveForRecovery(
        DateTimeOffset wallNowUtc,
        long monotonicTicks,
        SessionEndReason endReason = SessionEndReason.Shutdown)
    {
        lock (_sync)
        {
            var snapshots = new List<UsageSession>();
            foreach (var slice in _pendingSlices)
            {
                if (slice.NeedsFlush)
                    snapshots.Add(slice.ToSessionSnapshot());
            }

            var liveDelta = TimeSpan.Zero;
            if (_currentApp is not null && IsCountingState(_state))
            {
                if (_lastMonotonicTicks is long prevMono)
                {
                    var raw = Stopwatch.GetElapsedTime(prevMono, monotonicTicks);
                    if (raw > TimeSpan.Zero)
                        liveDelta = raw > _maxStepGap ? _maxStepGap : raw;
                }
                else if (_lastTickUtc is DateTimeOffset prevWall && wallNowUtc > prevWall)
                {
                    var raw = wallNowUtc - prevWall;
                    liveDelta = raw > _maxStepGap ? _maxStepGap : raw;
                }
            }

            if (_currentSlice is not null)
            {
                var tailSnap = _currentSlice.ToRecoveryTailSnapshot(
                    liveDelta,
                    _state == TrackingState.Active,
                    _residualActiveSpan,
                    _residualIdleSpan,
                    wallNowUtc,
                    endReason);
                if (tailSnap is not null)
                    snapshots.Add(tailSnap);
            }
            else if (_currentApp is not null && IsCountingState(_state) && liveDelta >= TimeSpan.FromSeconds(1))
            {
                var startUtc = wallNowUtc - liveDelta;
                var localStart = TimeZoneInfo.ConvertTime(startUtc, CurrentTimeZone);
                var secs = (int)Math.Floor(liveDelta.TotalSeconds);
                snapshots.Add(new UsageSession
                {
                    SessionGroupId = _currentGroupId ?? Guid.NewGuid().ToString("N"),
                    AppId = _currentApp.Id,
                    ExecutableName = _currentApp.ExecutableName,
                    DisplayName = _currentApp.DisplayName,
                    ExecutablePath = _currentApp.ExecutablePath,
                    Category = _currentApp.Category,
                    StartUtc = startUtc,
                    EndUtc = wallNowUtc,
                    LocalDate = localStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    LocalHour = localStart.Hour,
                    ActiveSeconds = _state == TrackingState.Active ? secs : 0,
                    IdleSeconds = _state == TrackingState.Active ? 0 : secs,
                    EndReason = endReason,
                    AllowMetricOverwrite = false
                });
            }

            return snapshots;
        }
    }

    public void MarkFlushed(IReadOnlyList<PendingCommitItem> committed)
    {
        lock (_sync)
        {
            foreach (var item in committed)
            {
                item.Slice.MarkCheckpointed(item.Snapshot.ActiveSeconds, item.Snapshot.IdleSeconds, item.WasClosedAtSnapshot);
            }

            var cutoffUtc = (_lastTickUtc ?? DateTimeOffset.UtcNow) - TimeSpan.FromMinutes(20);
            for (var i = _pendingSlices.Count - 1; i >= 0; i--)
            {
                var slice = _pendingSlices[i];
                if (!slice.IsClosed ||
                    slice.RequiresMetricOverwrite ||
                    slice.WholeActiveSeconds > slice.CheckpointedActiveSeconds ||
                    slice.WholeIdleSeconds > slice.CheckpointedIdleSeconds)
                {
                    continue;
                }

                if (_pendingSlices.Count > 48 || slice.EndUtc < cutoffUtc)
                {
                    _pendingSlices.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Moves recently accrued active time (the pre-detection idle window before threshold tripped)
    /// from active to idle across current and recent slices, including already checkpointed ones.
    /// </summary>
    public TimeSpan ReclassifyRecentActiveToIdle(TimeSpan maxDuration)
    {
        if (maxDuration <= TimeSpan.Zero)
            return TimeSpan.Zero;

        lock (_sync)
        {
            var remaining = maxDuration;
            var totalMoved = TimeSpan.Zero;

            if (_currentSlice is not null)
            {
                var moved = _currentSlice.MoveActiveToIdle(remaining);
                remaining -= moved;
                totalMoved += moved;
            }

            for (var i = _pendingSlices.Count - 1; i >= 0 && remaining > TimeSpan.Zero; i--)
            {
                var slice = _pendingSlices[i];
                if (slice.EndReason is SessionEndReason.Paused
                    or SessionEndReason.Locked
                    or SessionEndReason.Suspended
                    or SessionEndReason.Shutdown
                    or SessionEndReason.Idle)
                {
                    break;
                }

                var moved = slice.MoveActiveToIdle(remaining);
                remaining -= moved;
                totalMoved += moved;
            }

            if (remaining > TimeSpan.Zero && _residualActiveSpan > TimeSpan.Zero)
            {
                var moveResidual = remaining < _residualActiveSpan ? remaining : _residualActiveSpan;
                _residualActiveSpan -= moveResidual;
                _residualIdleSpan += moveResidual;
                totalMoved += moveResidual;
            }

            return totalMoved;
        }
    }

    public IReadOnlyList<UsageSession> GetUnflushedLiveDeltas(DateOnly date)
    {
        var targetDateStr = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        lock (_sync)
        {
            var deltas = new List<UsageSession>();

            void TryAddDelta(BufferedSlice slice)
            {
                if (!string.Equals(slice.LocalDate, targetDateStr, StringComparison.Ordinal))
                    return;

                var unpersistedActive = slice.WholeActiveSeconds - slice.CheckpointedActiveSeconds;
                var unpersistedIdle = slice.WholeIdleSeconds - slice.CheckpointedIdleSeconds;
                if (!slice.RequiresMetricOverwrite)
                {
                    unpersistedActive = Math.Max(0, unpersistedActive);
                    unpersistedIdle = Math.Max(0, unpersistedIdle);
                }

                if (unpersistedActive == 0 && unpersistedIdle == 0)
                    return;

                deltas.Add(new UsageSession
                {
                    SessionGroupId = slice.SessionGroupId,
                    AppId = slice.App.Id,
                    ExecutableName = slice.App.ExecutableName,
                    DisplayName = slice.App.DisplayName,
                    ExecutablePath = slice.App.ExecutablePath,
                    Category = slice.App.Category,
                    StartUtc = slice.StartUtc,
                    EndUtc = slice.EndUtc,
                    LocalDate = slice.LocalDate,
                    LocalHour = slice.LocalHour,
                    ActiveSeconds = unpersistedActive,
                    IdleSeconds = unpersistedIdle,
                    EndReason = slice.EndReason
                });
            }

            foreach (var slice in _pendingSlices)
                TryAddDelta(slice);

            if (_currentSlice is not null)
                TryAddDelta(_currentSlice);

            return deltas;
        }
    }

    private void AccumulateInterval(DateTimeOffset startUtc, DateTimeOffset endUtc, bool isActive)
    {
        var tz = CurrentTimeZone;
        var cursorUtc = startUtc;
        while (cursorUtc < endUtc)
        {
            var localStart = TimeZoneInfo.ConvertTime(cursorUtc, tz);
            var nextHourLocal = new DateTimeOffset(
                localStart.Year,
                localStart.Month,
                localStart.Day,
                localStart.Hour,
                0,
                0,
                localStart.Offset).AddHours(1);

            var nextBoundaryUtc = nextHourLocal.ToUniversalTime();
            var segmentEndUtc = endUtc <= nextBoundaryUtc ? endUtc : nextBoundaryUtc;

            if (segmentEndUtc <= cursorUtc)
            {
                segmentEndUtc = endUtc;
            }

            var localDate = localStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var localHour = localStart.Hour;
            var segmentSpan = segmentEndUtc - cursorUtc;

            EnsureSliceForBucket(localDate, localHour, cursorUtc);

            if (isActive && _residualActiveSpan > TimeSpan.Zero)
            {
                segmentSpan += _residualActiveSpan;
                _residualActiveSpan = TimeSpan.Zero;
            }
            else if (!isActive && _residualIdleSpan > TimeSpan.Zero)
            {
                segmentSpan += _residualIdleSpan;
                _residualIdleSpan = TimeSpan.Zero;
            }

            _currentSlice!.AddDuration(segmentSpan, segmentEndUtc, isActive);

            cursorUtc = segmentEndUtc;
        }
    }

    private void EnsureSliceForBucket(string localDate, int localHour, DateTimeOffset startUtc)
    {
        if (_currentSlice is not null &&
            string.Equals(_currentSlice.LocalDate, localDate, StringComparison.Ordinal) &&
            _currentSlice.LocalHour == localHour)
        {
            return;
        }

        if (_currentSlice is not null)
        {
            var reason = string.Equals(_currentSlice.LocalDate, localDate, StringComparison.Ordinal)
                ? SessionEndReason.Checkpoint
                : SessionEndReason.MidnightSplit;
            CloseCurrentSlice(reason);
        }

        _currentGroupId ??= Guid.NewGuid().ToString("N");
        _currentSlice = new BufferedSlice(_currentGroupId, _currentApp!, startUtc, localDate, localHour);
    }

    private void StartNewGroup(AppRecord app, DateTimeOffset nowUtc)
    {
        _currentApp = app;
        _currentGroupId = Guid.NewGuid().ToString("N");
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, CurrentTimeZone);
        _currentSlice = new BufferedSlice(
            _currentGroupId,
            app,
            nowUtc,
            localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            localNow.Hour);
    }

    private void CloseCurrentSlice(SessionEndReason reason)
    {
        if (_currentSlice is null)
            return;

        _residualActiveSpan += _currentSlice.ConsumeSubSecondActiveRemainder();
        _residualIdleSpan += _currentSlice.ConsumeSubSecondIdleRemainder();
        _currentSlice.Close(reason);
        if (_currentSlice.WholeActiveSeconds > 0 || _currentSlice.WholeIdleSeconds > 0)
        {
            _pendingSlices.Add(_currentSlice);
        }
        _currentSlice = null;
    }

    private static bool IsCountingState(TrackingState state) =>
        state is TrackingState.Active or TrackingState.Idle;

    private static bool AppsEqual(AppRecord? a, AppRecord? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.ExecutableName, b.ExecutableName, StringComparison.OrdinalIgnoreCase);
    }

    private static SessionEndReason MapEndReason(TrackingState state) => state switch
    {
        TrackingState.Paused => SessionEndReason.Paused,
        TrackingState.Locked => SessionEndReason.Locked,
        TrackingState.Suspended => SessionEndReason.Suspended,
        TrackingState.Stopped => SessionEndReason.Shutdown,
        TrackingState.Error => SessionEndReason.Shutdown,
        TrackingState.Recovering => SessionEndReason.Checkpoint,
        TrackingState.Unknown => SessionEndReason.Checkpoint,
        _ => SessionEndReason.AppSwitched
    };

    public sealed record PendingCommitItem(BufferedSlice Slice, UsageSession Snapshot, bool WasClosedAtSnapshot = false);

    public sealed class BufferedSlice
    {
        private TimeSpan _activeSpan;
        private TimeSpan _idleSpan;
        private bool _closePendingFlush;

        public BufferedSlice(
            string sessionGroupId,
            AppRecord app,
            DateTimeOffset startUtc,
            string localDate,
            int localHour)
        {
            SessionGroupId = sessionGroupId;
            App = app;
            StartUtc = startUtc;
            EndUtc = startUtc;
            LocalDate = localDate;
            LocalHour = localHour;
        }

        public string SessionGroupId { get; }
        public AppRecord App { get; }
        public DateTimeOffset StartUtc { get; }
        public DateTimeOffset EndUtc { get; private set; }
        public string LocalDate { get; }
        public int LocalHour { get; }
        public SessionEndReason EndReason { get; private set; } = SessionEndReason.Checkpoint;
        public bool IsClosed { get; private set; }
        public int CheckpointedActiveSeconds { get; private set; }
        public int CheckpointedIdleSeconds { get; private set; }
        public bool RequiresMetricOverwrite { get; private set; }

        public int WholeActiveSeconds => (int)Math.Floor(_activeSpan.TotalSeconds);
        public int WholeIdleSeconds => (int)Math.Floor(_idleSpan.TotalSeconds);

        public bool NeedsFlush =>
            RequiresMetricOverwrite ||
            ((WholeActiveSeconds > 0 || WholeIdleSeconds > 0) &&
             (WholeActiveSeconds > CheckpointedActiveSeconds ||
              WholeIdleSeconds > CheckpointedIdleSeconds ||
              _closePendingFlush));

        public void AddDuration(TimeSpan duration, DateTimeOffset endUtc, bool isActive)
        {
            if (duration <= TimeSpan.Zero)
                return;

            if (isActive)
                _activeSpan += duration;
            else
                _idleSpan += duration;

            if (endUtc > EndUtc)
                EndUtc = endUtc;
        }

        public TimeSpan MoveActiveToIdle(TimeSpan maxToMove)
        {
            if (maxToMove <= TimeSpan.Zero || _activeSpan <= TimeSpan.Zero)
                return TimeSpan.Zero;

            var moved = maxToMove < _activeSpan ? maxToMove : _activeSpan;
            _activeSpan -= moved;
            _idleSpan += moved;

            if (CheckpointedActiveSeconds > 0 || CheckpointedIdleSeconds > 0)
                RequiresMetricOverwrite = true;

            return moved;
        }

        public void Close(SessionEndReason reason)
        {
            EndReason = reason;
            if (!IsClosed)
            {
                IsClosed = true;
                _closePendingFlush = true;
            }
        }

        public void MarkCheckpointed(int activeSeconds, int idleSeconds, bool wasClosedAtSnapshot = false)
        {
            if (WholeActiveSeconds == activeSeconds && WholeIdleSeconds == idleSeconds)
            {
                CheckpointedActiveSeconds = activeSeconds;
                CheckpointedIdleSeconds = idleSeconds;
                RequiresMetricOverwrite = false;
                if (wasClosedAtSnapshot)
                    _closePendingFlush = false;
            }
            else if (WholeActiveSeconds < activeSeconds)
            {
                // Back-dating lowered active after snapshot was taken; preserve overwrite requirement for next flush.
                CheckpointedActiveSeconds = Math.Max(CheckpointedActiveSeconds, activeSeconds);
                CheckpointedIdleSeconds = Math.Max(CheckpointedIdleSeconds, idleSeconds);
                RequiresMetricOverwrite = true;
            }
            else
            {
                if (activeSeconds > CheckpointedActiveSeconds)
                    CheckpointedActiveSeconds = activeSeconds;
                if (idleSeconds > CheckpointedIdleSeconds)
                    CheckpointedIdleSeconds = idleSeconds;
            }
        }

        public TimeSpan ConsumeSubSecondActiveRemainder()
        {
            var whole = WholeActiveSeconds;
            var rem = _activeSpan - TimeSpan.FromSeconds(whole);
            if (rem <= TimeSpan.Zero)
                return TimeSpan.Zero;

            _activeSpan = TimeSpan.FromSeconds(whole);
            return rem;
        }

        public TimeSpan ConsumeSubSecondIdleRemainder()
        {
            var whole = WholeIdleSeconds;
            var rem = _idleSpan - TimeSpan.FromSeconds(whole);
            if (rem <= TimeSpan.Zero)
                return TimeSpan.Zero;

            _idleSpan = TimeSpan.FromSeconds(whole);
            return rem;
        }

        public UsageSession ToSessionSnapshot() => new()
        {
            SessionGroupId = SessionGroupId,
            AppId = App.Id,
            ExecutableName = App.ExecutableName,
            DisplayName = App.DisplayName,
            ExecutablePath = App.ExecutablePath,
            Category = App.Category,
            StartUtc = StartUtc,
            EndUtc = EndUtc,
            LocalDate = LocalDate,
            LocalHour = LocalHour,
            ActiveSeconds = WholeActiveSeconds,
            IdleSeconds = WholeIdleSeconds,
            EndReason = EndReason,
            AllowMetricOverwrite = RequiresMetricOverwrite
        };

        public UsageSession? ToRecoveryTailSnapshot(
            TimeSpan liveDelta,
            bool liveIsActive,
            TimeSpan residualActive,
            TimeSpan residualIdle,
            DateTimeOffset wallNowUtc,
            SessionEndReason shutdownReason)
        {
            var projActiveSpan = _activeSpan + residualActive + (liveIsActive ? liveDelta : TimeSpan.Zero);
            var projIdleSpan = _idleSpan + residualIdle + (!liveIsActive ? liveDelta : TimeSpan.Zero);
            var projActive = (int)Math.Floor(projActiveSpan.TotalSeconds);
            var projIdle = (int)Math.Floor(projIdleSpan.TotalSeconds);

            var hasDelta = projActive > CheckpointedActiveSeconds || projIdle > CheckpointedIdleSeconds || RequiresMetricOverwrite;
            var needsClosureSave = !IsClosed && (projActive > 0 || projIdle > 0);
            if (!hasDelta && !needsClosureSave)
                return null;

            return new UsageSession
            {
                SessionGroupId = SessionGroupId,
                AppId = App.Id,
                ExecutableName = App.ExecutableName,
                DisplayName = App.DisplayName,
                ExecutablePath = App.ExecutablePath,
                Category = App.Category,
                StartUtc = StartUtc,
                EndUtc = wallNowUtc > EndUtc ? wallNowUtc : EndUtc,
                LocalDate = LocalDate,
                LocalHour = LocalHour,
                ActiveSeconds = projActive,
                IdleSeconds = projIdle,
                EndReason = IsClosed ? EndReason : shutdownReason,
                AllowMetricOverwrite = RequiresMetricOverwrite
            };
        }
    }
}
