using System.Collections.Concurrent;
using System.Diagnostics;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.ProcessMonitor;

public sealed class WindowProcessResolver
{
    private static readonly HashSet<string> IgnoredExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockapp.exe",
        "logonui.exe",
        "idle",
        "system"
    };

    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly ConcurrentDictionary<string, string?> _fileDescriptionCache = new(StringComparer.OrdinalIgnoreCase);

    public ForegroundAppInfo? ResolveForegroundApp()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        return ResolveFromWindow(hwnd);
    }

    public ForegroundAppInfo? ResolveFromWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return null;

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)_ownProcessId)
            return null;

        var exePath = TryGetProcessExecutablePath(pid);
        var exeName = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetFileName(exePath);

        // UWP apps run inside ApplicationFrameHost.exe; resolve the real hosted CoreWindow child PID.
        if (string.Equals(exeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            var childPid = ResolveUwpChildProcessId(hwnd, pid);
            if (childPid != 0 && childPid != (uint)_ownProcessId)
            {
                var childPath = TryGetProcessExecutablePath(childPid);
                if (!string.IsNullOrWhiteSpace(childPath))
                {
                    pid = childPid;
                    exePath = childPath;
                    exeName = Path.GetFileName(childPath);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(exeName))
        {
            exeName = TryFallbackProcessName(pid);
        }

        if (string.IsNullOrWhiteSpace(exeName))
            return null;

        var normalizedExe = exeName.Trim().ToLowerInvariant();
        if (IgnoredExecutables.Contains(normalizedExe))
            return null;

        var fileDescription = GetCachedFileDescription(exePath);
        var displayName = AppCategorizer.ResolveFriendlyName(normalizedExe, fileDescription);

        return new ForegroundAppInfo(
            (int)pid,
            normalizedExe,
            displayName,
            exePath,
            DateTimeOffset.UtcNow);
    }

    private static uint ResolveUwpChildProcessId(IntPtr parentHwnd, uint hostPid)
    {
        uint foundPid = 0;
        NativeMethods.EnumChildWindows(parentHwnd, (childHwnd, lParam) =>
        {
            _ = NativeMethods.GetWindowThreadProcessId(childHwnd, out var childPid);
            if (childPid != 0 && childPid != hostPid)
            {
                foundPid = childPid;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return foundPid;
    }

    private static string? TryGetProcessExecutablePath(uint pid)
    {
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0)
            {
                return new string(buffer, 0, (int)size);
            }
            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static string? TryFallbackProcessName(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName + ".exe";
        }
        catch
        {
            return null;
        }
    }

    private string? GetCachedFileDescription(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return null;

        if (_fileDescriptionCache.TryGetValue(exePath, out var cached))
            return cached;

        string? description = null;
        try
        {
            if (File.Exists(exePath))
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                description = !string.IsNullOrWhiteSpace(info.ProductName)
                    ? info.ProductName
                    : info.FileDescription;
            }
        }
        catch
        {
            description = null;
        }

        if (_fileDescriptionCache.Count < 512)
        {
            _fileDescriptionCache.TryAdd(exePath, description);
        }

        return description;
    }
}
