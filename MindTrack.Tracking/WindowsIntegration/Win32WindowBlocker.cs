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
            if (!VerifyLiveProcessExecutableMatches(fgPid, executableName))
                return false;
            return NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
        }

        // Check if foreground window is a UWP host whose child belongs to expectedProcessId.
        var childMatched = false;
        uint matchedChildPid = 0;
        NativeMethods.EnumChildWindows(hwnd, (childHwnd, lParam) =>
        {
            _ = NativeMethods.GetWindowThreadProcessId(childHwnd, out var childPid);
            if (childPid == (uint)expectedProcessId)
            {
                childMatched = true;
                matchedChildPid = childPid;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return childMatched &&
               VerifyLiveProcessExecutableMatches(matchedChildPid, executableName) &&
               NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
    }

    private static bool VerifyLiveProcessExecutableMatches(uint pid, string expectedExecutableName)
    {
        var normalizedExpected = expectedExecutableName.Trim();
        if (string.IsNullOrEmpty(normalizedExpected))
            return false;

        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            var buf = new char[2048];
            var size = (uint)buf.Length;
            if (!NativeMethods.QueryFullProcessImageName(handle, 0, buf, ref size) || size == 0)
                return false;

            var exe = Path.GetFileName(new string(buf, 0, (int)size));
            if (string.IsNullOrWhiteSpace(exe) || ProtectedShellApps.Contains(exe))
                return false;

            return string.Equals(exe, normalizedExpected, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }
}
