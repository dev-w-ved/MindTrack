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
    private static readonly TimeSpan ClockJumpTolerance = TimeSpan.FromSeconds(15);

    private readonly object _sync = new();
    private readonly TimeZoneInfo? _explicitTimeZone;
    private readonly Func<TimeZoneInfo>? _timeZoneProvider;
    private readonly TimeSpan _maxStepGap;
    private readonly List<BufferedSlice> _pendingSlices = [];

    private BufferedSlice? _currentSlice;
    private AppRecord? _currentApp;
    private string? _currentGroupId;
    private DateTimeOffset? _lastTickUtc;
    private DateTimeOffset? _attributedUtc;
    private long? _lastMonotonicTicks;
    private TrackingState _state = TrackingState.Stopped;
    private TimeSpan _residualActiveSpan;
    private TimeSpan _residualIdleSpan;
    private TimeSpan _excludedNullActiveSpan;
    private TimeSpan _unattributedGapDuration;
    private GapClassification _lastGapClassification = GapClassification.None;

    public SessionTimeAccumulator(
        TimeZoneInfo? timeZone = null,
        TimeSpan? maxStepGap = null,
        Func<TimeZoneInfo>? timeZoneProvider = null)
    {
        _explicitTimeZone = timeZone;
        _timeZoneProvider = timeZoneProvider;
        _maxStepGap = maxStepGap ?? DefaultMaxStepGap;
    }

    private TimeZoneInfo CurrentTimeZone => _timeZoneProvider?.Invoke() ?? _explicitTimeZone ?? TimeZoneInfo.Local;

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
    /// and a monotonically consistent anchored calendar timeline for local hour/day attribution.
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
                _attributedUtc = wallNowUtc;
                _state = targetState;
                if (IsCountingState(targetState) && foregroundApp is not null)
                {
                    StartNewGroup(foregroundApp, wallNowUtc);
                }
                return;
            }

            if (monotonicTicks < _lastMonotonicTicks.Value)
            {
                // Reject out-of-order monotonic samples so a preempted caller never rewinds duration accounting.
                ApplyStateTransition(_lastTickUtc ?? wallNowUtc, targetState, foregroundApp);
                return;
            }

            var elapsed = Stopwatch.GetElapsedTime(_lastMonotonicTicks.Value, monotonicTicks);
            var prevWall = _lastTickUtc;
            var prevAttributed = _attributedUtc ?? wallNowUtc;

            _lastMonotonicTicks = monotonicTicks;
            _lastTickUtc = wallNowUtc;

            if (elapsed > TimeSpan.Zero)
            {
                RecordGapMetrics(elapsed, _state);
            }

            if (elapsed > TimeSpan.Zero && _currentApp is not null && IsCountingState(_state))
            {
                var (segStartUtc, segEndUtc) = ResolveAttributionInterval(prevWall, prevAttributed, wallNowUtc, elapsed);
                _attributedUtc = segEndUtc;
                AccumulateInterval(segStartUtc, segEndUtc, _state == TrackingState.Active);
            }
            else if (elapsed > TimeSpan.Zero && _currentApp is null && _state == TrackingState.Active)
            {
                _excludedNullActiveSpan += elapsed;
            }
            else if (elapsed <= TimeSpan.Zero && prevWall.HasValue && wallNowUtc >= prevWall.Value)
            {
                _attributedUtc = wallNowUtc;
            }

            var appWillChange = !AppsEqual(_currentApp, foregroundApp) ||
                                !IsCountingState(_state) ||
                                !IsCountingState(targetState) ||
                                _currentGroupId is null;
            ApplyStateTransition(wallNowUtc, targetState, foregroundApp);
            if (foregroundApp is not null || (targetState != TrackingState.Active && targetState != TrackingState.Idle))
            {
                _excludedNullActiveSpan = TimeSpan.Zero;
            }
            if (appWillChange)
            {
                _attributedUtc = wallNowUtc;
            }
        }
    }

    private (DateTimeOffset StartUtc, DateTimeOffset EndUtc) ResolveAttributionInterval(
        DateTimeOffset? prevWallUtc,
        DateTimeOffset prevAttributedUtc,
        DateTimeOffset wallNowUtc,
        TimeSpan elapsed)
    {
        var clamped = elapsed > _maxStepGap ? _maxStepGap : elapsed;
        var wallDelta = prevWallUtc.HasValue ? wallNowUtc - prevWallUtc.Value : elapsed;
        var clockJumpedBackward = wallNowUtc < prevAttributedUtc || wallDelta < TimeSpan.Zero;
        var clockDesynced = Math.Abs((wallDelta - elapsed).TotalSeconds) > ClockJumpTolerance.TotalSeconds;

        if (clockJumpedBackward || clockDesynced)
        {
            // Separate elapsed duration from wall-clock anomalies: advance the active slice cleanly forward
            // from its previous attributed position without inflating across forward jumps or reversing backward.
            return (prevAttributedUtc, prevAttributedUtc + clamped);
        }

        // Normal synchronous progression (including legitimate un-notified sleep gaps > _maxStepGap):
        // keep attributed start anchored so no second overlaps previously attributed slices.
        var candidateStart = wallNowUtc - clamped;
        if (candidateStart < prevAttributedUtc)
        {
            return (prevAttributedUtc, prevAttributedUtc + clamped);
        }

        return (candidateStart, wallNowUtc);
    }

    public void ResetMonotonicAnchor(DateTimeOffset wallNowUtc, long monotonicTicks)
    {
        lock (_sync)
        {
            _lastTickUtc = wallNowUtc;
            _attributedUtc = wallNowUtc;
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
            _attributedUtc = null;
            _lastMonotonicTicks = null;
            _residualActiveSpan = TimeSpan.Zero;
            _residualIdleSpan = TimeSpan.Zero;
            _excludedNullActiveSpan = TimeSpan.Zero;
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
                    var prevWall = _lastTickUtc;
                    var prevAttributed = _attributedUtc ?? wallNowUtc;
                    var (segStartUtc, segEndUtc) = ResolveAttributionInterval(prevWall, prevAttributed, wallNowUtc, elapsed);
                    _attributedUtc = segEndUtc;
                    AccumulateInterval(segStartUtc, segEndUtc, _state == TrackingState.Active);
                }
            }
            else if (_lastTickUtc is not null && wallNowUtc > _lastTickUtc.Value && _currentApp is not null && IsCountingState(_state))
            {
                var delta = wallNowUtc - _lastTickUtc.Value;
                var effectiveEnd = delta > _maxStepGap ? _lastTickUtc.Value + _maxStepGap : wallNowUtc;
                AccumulateInterval(_lastTickUtc.Value, effectiveEnd, _state == TrackingState.Active);
                _attributedUtc = effectiveEnd;
            }

            _lastTickUtc = wallNowUtc;
            _attributedUtc = wallNowUtc;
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
    /// <paramref name="monotonicTicks"/> using the same hour, midnight, and DST bucket-splitting logic as
    /// <see cref="ForceCloseCurrent(DateTimeOffset, long, SessionEndReason)"/> without mutating live state.
    /// </summary>
    public IReadOnlyList<UsageSession> SnapshotAllPendingIncludingLiveForRecovery(
        DateTimeOffset wallNowUtc,
        long monotonicTicks,
        SessionEndReason endReason = SessionEndReason.Shutdown)
    {
        SessionTimeAccumulator clone;
        lock (_sync)
        {
            clone = CreateSnapshotCloneUnsafe();
        }

        clone.ForceCloseCurrent(wallNowUtc, monotonicTicks, endReason);
        return clone.SnapshotForFlush()
            .Select(x => x.Snapshot)
            .ToList();
    }

    private SessionTimeAccumulator CreateSnapshotCloneUnsafe()
    {
        var clone = new SessionTimeAccumulator(_explicitTimeZone, _maxStepGap, _timeZoneProvider)
        {
            _currentApp = _currentApp,
            _currentGroupId = _currentGroupId,
            _lastTickUtc = _lastTickUtc,
            _attributedUtc = _attributedUtc,
            _lastMonotonicTicks = _lastMonotonicTicks,
            _state = _state,
            _residualActiveSpan = _residualActiveSpan,
            _residualIdleSpan = _residualIdleSpan,
            _unattributedGapDuration = _unattributedGapDuration,
            _lastGapClassification = _lastGapClassification,
            _currentSlice = _currentSlice?.Clone()
        };

        foreach (var slice in _pendingSlices)
        {
            clone._pendingSlices.Add(slice.Clone());
        }

        return clone;
    }

    public void MarkFlushed(IReadOnlyList<PendingCommitItem> committed)
    {
        lock (_sync)
        {
            foreach (var item in committed)
            {
                item.Slice.MarkCheckpointed(item.Snapshot.ActiveSeconds, item.Snapshot.IdleSeconds, item.WasClosedAtSnapshot);
            }

            // Retain closed slices across the maximum supported idle threshold (60m) plus margin for backdating.
            var cutoffUtc = (_lastTickUtc ?? DateTimeOffset.UtcNow) - TimeSpan.FromMinutes(65);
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

                if (_pendingSlices.Count > 96 || slice.EndUtc < cutoffUtc)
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
            var effectiveMax = maxDuration - _excludedNullActiveSpan;
            _excludedNullActiveSpan = TimeSpan.Zero;
            if (effectiveMax <= TimeSpan.Zero)
                return TimeSpan.Zero;

            var remaining = effectiveMax;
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
            else
            {
                // Detect mid-hour DST transitions (e.g. 30-min offset shifts, midnight DST, or spring-forward skips)
                // and narrow to the exact local hour/date boundary so no second is misattributed.
                var probeEndLocal = TimeZoneInfo.ConvertTime(segmentEndUtc - TimeSpan.FromTicks(1), tz);
                if (probeEndLocal.Year != localStart.Year ||
                    probeEndLocal.Month != localStart.Month ||
                    probeEndLocal.Day != localStart.Day ||
                    probeEndLocal.Hour != localStart.Hour)
                {
                    var lo = cursorUtc.UtcTicks;
                    var hi = segmentEndUtc.UtcTicks;
                    while (lo + TimeSpan.TicksPerMillisecond < hi)
                    {
                        var mid = lo + ((hi - lo) / 2);
                        var midLocal = TimeZoneInfo.ConvertTime(new DateTimeOffset(mid, TimeSpan.Zero), tz);
                        if (midLocal.Year == localStart.Year &&
                            midLocal.Month == localStart.Month &&
                            midLocal.Day == localStart.Day &&
                            midLocal.Hour == localStart.Hour)
                        {
                            lo = mid;
                        }
                        else
                        {
                            hi = mid;
                        }
                    }

                    segmentEndUtc = new DateTimeOffset(hi, TimeSpan.Zero);
                    if (segmentEndUtc <= cursorUtc)
                        segmentEndUtc = endUtc;
                }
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
        if (a.Id > 0 && b.Id > 0 && a.Id != b.Id)
            return false;

        return string.Equals(a.EffectiveIdentityKey, b.EffectiveIdentityKey, StringComparison.OrdinalIgnoreCase);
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
        public AppRecord App { get; private set; }
        public DateTimeOffset StartUtc { get; }

        internal void UpdateAppRecord(AppRecord updated)
        {
            if (updated is not null)
                App = updated;
        }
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

        public UsageSession ToSessionSnapshot()
        {
            var effectiveKey = App.EffectiveIdentityKey;
            var pfn = App.PackageFamilyName;
            if (string.IsNullOrWhiteSpace(pfn) &&
                effectiveKey.StartsWith("pkg:", StringComparison.OrdinalIgnoreCase))
            {
                var pipe = effectiveKey.IndexOf('|');
                if (pipe > 4)
                    pfn = effectiveKey[4..pipe];
            }

            return new UsageSession
            {
                SessionGroupId = SessionGroupId,
                AppId = App.Id,
                ExecutableName = App.ExecutableName,
                DisplayName = App.DisplayName,
                ExecutablePath = App.ExecutablePath,
                PackageFamilyName = pfn,
                IdentityKey = effectiveKey,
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
        }

        public BufferedSlice Clone() => new(SessionGroupId, App, StartUtc, LocalDate, LocalHour)
        {
            _activeSpan = _activeSpan,
            _idleSpan = _idleSpan,
            _closePendingFlush = _closePendingFlush,
            EndUtc = EndUtc,
            EndReason = EndReason,
            IsClosed = IsClosed,
            CheckpointedActiveSeconds = CheckpointedActiveSeconds,
            CheckpointedIdleSeconds = CheckpointedIdleSeconds,
            RequiresMetricOverwrite = RequiresMetricOverwrite
        };
    }
}
