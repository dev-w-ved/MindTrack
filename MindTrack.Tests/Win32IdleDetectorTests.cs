using MindTrack.Tracking.IdleDetection;
using Xunit;

namespace MindTrack.Tests;

public sealed class Win32IdleDetectorTests
{
    [Fact]
    public void ComputeElapsedMilliseconds_Handles32BitTickWraparound()
    {
        uint lastInput = 0xFFFFFFF0;
        uint now = 0x00000010;

        var elapsed = Win32IdleDetector.ComputeElapsedMilliseconds(now, lastInput);
        Assert.Equal(32u, elapsed);
    }
}
