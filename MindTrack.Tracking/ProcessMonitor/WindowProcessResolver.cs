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
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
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
                else
                {
                    var fallbackChildName = TryFallbackProcessName(childPid);
                    if (!string.IsNullOrWhiteSpace(fallbackChildName))
                    {
                        pid = childPid;
                        exePath = null;
                        exeName = fallbackChildName;
                    }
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

    private uint ResolveUwpChildProcessId(IntPtr parentHwnd, uint hostPid)
    {
        uint coreWindowPid = 0;
        uint firstOtherPid = 0;
        var classBuf = new char[128];

        NativeMethods.EnumChildWindows(parentHwnd, (childHwnd, lParam) =>
        {
            _ = NativeMethods.GetWindowThreadProcessId(childHwnd, out var childPid);
            if (childPid == 0 || childPid == hostPid || childPid == (uint)_ownProcessId)
                return true;

            if (firstOtherPid == 0)
                firstOtherPid = childPid;

            var len = NativeMethods.GetClassName(childHwnd, classBuf, classBuf.Length);
            if (len > 0)
            {
                var className = new string(classBuf, 0, len);
                if (string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
                {
                    coreWindowPid = childPid;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        return coreWindowPid != 0 ? coreWindowPid : firstOtherPid;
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
            return string.IsNullOrWhiteSpace(proc.ProcessName) ? null : proc.ProcessName + ".exe";
        }
        catch (ArgumentException)
        {
            // Process exited before resolution.
            return null;
        }
        catch (InvalidOperationException)
        {
            // Process exited while reading ProcessName.
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Elevated or protected process denied metadata access.
            return null;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "ProcessLookup", $"Fallback process lookup failed for PID {pid}", ex);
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
                description = !string.IsNullOrWhiteSpace(info.FileDescription)
                    ? info.FileDescription
                    : info.ProductName;
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "VersionInfo", $"Failed reading version info for '{Path.GetFileName(exePath)}'", ex);
            description = null;
        }

        if (_fileDescriptionCache.Count < 512)
        {
            _fileDescriptionCache.TryAdd(exePath, description);
        }

        return description;
    }
}
