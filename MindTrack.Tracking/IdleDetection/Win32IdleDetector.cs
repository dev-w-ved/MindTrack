using MindTrack.Core.Interfaces;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.IdleDetection;

public sealed class Win32IdleDetector : IIdleDetector
{
    public TimeSpan GetTimeSinceLastInput()
    {
        var lii = new NativeMethods.LASTINPUTINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.LASTINPUTINFO>()
        };

        if (!NativeMethods.GetLastInputInfo(ref lii))
            return TimeSpan.Zero;

        var nowTick = NativeMethods.GetTickCount();
        var elapsedMs = ComputeElapsedMilliseconds(nowTick, lii.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    public bool IsIdle(TimeSpan threshold)
    {
        if (threshold <= TimeSpan.Zero)
            return false;

        return GetTimeSinceLastInput() >= threshold;
    }

    /// <summary>
    /// Computes elapsed milliseconds between two 32-bit tick counts cleanly across 49.7-day wraparound.
    /// </summary>
    public static uint ComputeElapsedMilliseconds(uint currentTickCount, uint lastInputTickCount)
    {
        return unchecked(currentTickCount - lastInputTickCount);
    }
}
