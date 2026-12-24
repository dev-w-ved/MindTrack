namespace MindTrack.Core.Models;

/// <summary>
/// Productivity and wellbeing classification for tracked applications.
/// </summary>
public enum AppCategory
{
    Neutral = 0,
    Productive = 1,
    Entertainment = 2,
    Social = 3,
    Gaming = 4,
    Education = 5,
    Communication = 6
}

public enum AppThemeMode
{
    Dark = 0,
    Light = 1
}

public enum TrackingState
{
    Stopped = 0,
    Active = 1,
    Idle = 2,
    Paused = 3,
    Locked = 4,
    Suspended = 5,
    Recovering = 6,
    Error = 7,
    Unknown = 8
}

public enum SessionEndReason
{
    Checkpoint = 0,
    AppSwitched = 1,
    Idle = 2,
    Locked = 3,
    Suspended = 4,
    Paused = 5,
    MidnightSplit = 6,
    Shutdown = 7
}
