using MindTrack.Core.Interfaces;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.WindowsIntegration;

public sealed class Win32WindowBlocker : IWindowBlocker
{
    private static readonly HashSet<string> ProtectedShellApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe",
        "dwm.exe",
        "shellexperiencehost.exe",
        "startmenuexperiencehost.exe",
        "mindtrack.exe"
    };

    private readonly int _ownProcessId = Environment.ProcessId;

    public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName)
    {
        if (expectedProcessId <= 0 || expectedProcessId == _ownProcessId)
            return false;

        if (ProtectedShellApps.Contains(executableName.Trim()))
            return false;

        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var fgPid);
        if (fgPid == (uint)_ownProcessId || fgPid == 0)
            return false;

        if (fgPid == (uint)expectedProcessId)
        {
            return NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
        }

        // Check if foreground window is a UWP host whose child belongs to expectedProcessId.
        var childMatched = false;
        NativeMethods.EnumChildWindows(hwnd, (childHwnd, lParam) =>
        {
            _ = NativeMethods.GetWindowThreadProcessId(childHwnd, out var childPid);
            if (childPid == (uint)expectedProcessId)
            {
                childMatched = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return childMatched && NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
    }
}
