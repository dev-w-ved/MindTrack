using MindTrack.Core.Models;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class SessionTimeAccumulatorTests
{
    private static AppRecord MakeApp(long id, string exe, string name) => new()
    {
        Id = id,
        ExecutableName = exe,
        DisplayName = name,
        Category = AppCategory.Productive
    };

    [Fact]
    public void ActiveAndIdleTime_AreTrackedSeparately()
    {
        var tz = TimeZoneInfo.Utc;
        var acc = new SessionTimeAccumulator(tz);
        var app = MakeApp(1, "code.exe", "VS Code");
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        acc.AdvanceTo(t0, TrackingState.Active, app);
        acc.AdvanceTo(t0.AddSeconds(10), TrackingState.Active, app);
        acc.AdvanceTo(t0.AddSeconds(20), TrackingState.Idle, app);
        acc.AdvanceTo(t0.AddSeconds(30), TrackingState.Idle, app);
        acc.ForceCloseCurrent(t0.AddSeconds(35), SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        Assert.Single(items);
        Assert.Equal(20, items[0].Snapshot.ActiveSeconds);
        Assert.Equal(15, items[0].Snapshot.IdleSeconds);
        Assert.Equal(35, items[0].Snapshot.ElapsedSeconds);
    }

    [Fact]
    public void MidnightTransition_SplitsIntoTwoLocalDates()
    {
        var tz = TimeZoneInfo.Utc;
        var acc = new SessionTimeAccumulator(tz, TimeSpan.FromMinutes(5));
        var app = MakeApp(1, "code.exe", "VS Code");
        var t0 = new DateTimeOffset(2026, 12, 21, 23, 59, 45, TimeSpan.Zero);

        acc.AdvanceTo(t0, TrackingState.Active, app);
        acc.AdvanceTo(t0.AddSeconds(35), TrackingState.Active, app); // 00:00:20 next day
        acc.ForceCloseCurrent(t0.AddSeconds(35), SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        Assert.Equal(2, items.Count);

        var day1 = items[0].Snapshot;
        var day2 = items[1].Snapshot;

        Assert.Equal("2026-12-21", day1.LocalDate);
        Assert.Equal(23, day1.LocalHour);
        Assert.Equal(15, day1.ActiveSeconds);

        Assert.Equal("2026-12-22", day2.LocalDate);
        Assert.Equal(0, day2.LocalHour);
        Assert.Equal(20, day2.ActiveSeconds);
        Assert.Equal(day1.SessionGroupId, day2.SessionGroupId);
    }

    [Fact]
    public void SuddenSleepGap_IsClampedToMaxStepGap()
    {
        var tz = TimeZoneInfo.Utc;
        var acc = new SessionTimeAccumulator(tz, TimeSpan.FromSeconds(15));
        var app = MakeApp(1, "chrome.exe", "Google Chrome");
        var t0 = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

        acc.AdvanceTo(t0, TrackingState.Active, app);
        // Simulate 4-hour abrupt lid close without OS suspend signal
        acc.AdvanceTo(t0.AddHours(4), TrackingState.Active, app);
        acc.ForceCloseCurrent(t0.AddHours(4), SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        Assert.Single(items);
        Assert.Equal(15, items[0].Snapshot.ActiveSeconds);
    }

    [Fact]
    public void BackwardsClockShift_DoesNotCreateNegativeDuration()
    {
        var tz = TimeZoneInfo.Utc;
        var acc = new SessionTimeAccumulator(tz);
        var app = MakeApp(1, "code.exe", "VS Code");
        var t0 = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);

        acc.AdvanceTo(t0, TrackingState.Active, app);
        acc.AdvanceTo(t0.AddSeconds(10), TrackingState.Active, app);
        acc.AdvanceTo(t0.AddSeconds(-30), TrackingState.Active, app);
        acc.ForceCloseCurrent(t0.AddSeconds(12), SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        Assert.Single(items);
        Assert.True(items[0].Snapshot.ActiveSeconds >= 10);
    }

    [Fact]
    public void MarkFlushed_SubtractsCheckpointedSecondsFromLiveDeltas()
    {
        var tz = TimeZoneInfo.Utc;
        var acc = new SessionTimeAccumulator(tz);
        var app = MakeApp(1, "code.exe", "VS Code");
        var date = new DateOnly(2026, 12, 21);
        var t0 = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

        acc.AdvanceTo(t0, TrackingState.Active, app);
        acc.AdvanceTo(t0.AddSeconds(12), TrackingState.Active, app);

        var beforeFlush = acc.GetUnflushedLiveDeltas(date);
        Assert.Single(beforeFlush);
        Assert.Equal(12, beforeFlush[0].ActiveSeconds);

        var snapshot = acc.SnapshotForFlush();
        acc.MarkFlushed(snapshot);

        var afterFlush = acc.GetUnflushedLiveDeltas(date);
        Assert.Empty(afterFlush);

        acc.AdvanceTo(t0.AddSeconds(19), TrackingState.Active, app);
        var deltaAfterMore = acc.GetUnflushedLiveDeltas(date);
        Assert.Single(deltaAfterMore);
        Assert.Equal(7, deltaAfterMore[0].ActiveSeconds);
    }
}
