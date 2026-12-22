using System.Globalization;
using MindTrack.Core.Models;

namespace MindTrack.Tracking.SessionManager;

/// <summary>
/// Pure deterministic state & time-slice engine that accounts for active vs idle durations,
/// splits sessions cleanly across clock hours and midnight boundaries, and prevents negative
/// or anomalous sleep-gap durations.
/// </summary>
public sealed class SessionTimeAccumulator
{
    public static readonly TimeSpan DefaultMaxStepGap = TimeSpan.FromSeconds(15);

    private readonly object _sync = new();
    private readonly TimeZoneInfo _timeZone;
    private readonly TimeSpan _maxStepGap;
    private readonly List<BufferedSlice> _pendingSlices = [];

    private BufferedSlice? _currentSlice;
    private AppRecord? _currentApp;
    private string? _currentGroupId;
    private DateTimeOffset? _lastTickUtc;
    private TrackingState _state = TrackingState.Stopped;

    public SessionTimeAccumulator(TimeZoneInfo? timeZone = null, TimeSpan? maxStepGap = null)
    {
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        _maxStepGap = maxStepGap ?? DefaultMaxStepGap;
    }

    public TrackingState State
    {
        get { lock (_sync) return _state; }
    }

    public AppRecord? CurrentApp
    {
        get { lock (_sync) return _currentApp; }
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
                // Ignore backwards/duplicate clock timestamps without moving cursor backwards.
                return;
            }

            var rawDelta = nowUtc - prevUtc;
            var effectiveEndUtc = rawDelta > _maxStepGap ? prevUtc + _maxStepGap : nowUtc;

            // Credit elapsed time before switching state/app using the previous state and app.
            if (effectiveEndUtc > prevUtc && _currentApp is not null && IsCountingState(_state))
            {
                var countAsActive = _state == TrackingState.Active;
                AccumulateInterval(prevUtc, effectiveEndUtc, countAsActive);
            }

            _lastTickUtc = nowUtc;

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
            CloseCurrentSlice(reason);
            _currentGroupId = null;
        }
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
                    items.Add(new PendingCommitItem(slice, slice.ToSessionSnapshot()));
                }
            }

            if (_currentSlice is not null && _currentSlice.NeedsFlush)
            {
                items.Add(new PendingCommitItem(_currentSlice, _currentSlice.ToSessionSnapshot()));
            }

            return items;
        }
    }

    public void MarkFlushed(IReadOnlyList<PendingCommitItem> committed)
    {
        lock (_sync)
        {
            foreach (var item in committed)
            {
                item.Slice.MarkCheckpointed(item.Snapshot.ActiveSeconds, item.Snapshot.IdleSeconds);
                if (item.Slice.IsClosed)
                {
                    _pendingSlices.Remove(item.Slice);
                }
            }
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

                var unpersistedActive = Math.Max(0, slice.WholeActiveSeconds - slice.CheckpointedActiveSeconds);
                var unpersistedIdle = Math.Max(0, slice.WholeIdleSeconds - slice.CheckpointedIdleSeconds);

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
        var cursorUtc = startUtc;
        while (cursorUtc < endUtc)
        {
            var localStart = TimeZoneInfo.ConvertTime(cursorUtc, _timeZone);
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

            // Guard against DST edge where nextHourLocal might equal or precede cursorUtc.
            if (segmentEndUtc <= cursorUtc)
            {
                segmentEndUtc = endUtc;
            }

            var localDate = localStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var localHour = localStart.Hour;
            var segmentSpan = segmentEndUtc - cursorUtc;

            EnsureSliceForBucket(localDate, localHour, cursorUtc);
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
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, _timeZone);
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
        _ => SessionEndReason.AppSwitched
    };

    public sealed record PendingCommitItem(BufferedSlice Slice, UsageSession Snapshot);

    public sealed class BufferedSlice
    {
        private TimeSpan _activeSpan;
        private TimeSpan _idleSpan;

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

        public int WholeActiveSeconds => (int)Math.Floor(_activeSpan.TotalSeconds);
        public int WholeIdleSeconds => (int)Math.Floor(_idleSpan.TotalSeconds);

        public bool NeedsFlush =>
            (WholeActiveSeconds > 0 || WholeIdleSeconds > 0) &&
            (WholeActiveSeconds > CheckpointedActiveSeconds ||
             WholeIdleSeconds > CheckpointedIdleSeconds ||
             IsClosed);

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

        public void Close(SessionEndReason reason)
        {
            EndReason = reason;
            IsClosed = true;
        }

        public void MarkCheckpointed(int activeSeconds, int idleSeconds)
        {
            if (activeSeconds > CheckpointedActiveSeconds)
                CheckpointedActiveSeconds = activeSeconds;
            if (idleSeconds > CheckpointedIdleSeconds)
                CheckpointedIdleSeconds = idleSeconds;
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
            EndReason = EndReason
        };
    }
}
