using System.Collections.Concurrent;
using System.Diagnostics;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.ProcessMonitor;

internal interface IWindowProcessSystemProbe
{
    bool IsValidWindow(IntPtr hwnd);
    uint GetWindowProcessId(IntPtr hwnd);
    string? TryGetExecutablePath(uint pid);
    string? TryGetPackageFamilyName(uint pid);
    string? TryGetFallbackProcessName(uint pid);
    uint ResolveUwpChildProcessId(IntPtr parentHwnd, uint hostPid, int ownProcessId);
    string? GetFileDescription(string? exePath);

    bool TryGetProcessIdentity(uint pid, out string? executablePath, out string? packageFamilyName)
    {
        executablePath = TryGetExecutablePath(pid);
        packageFamilyName = TryGetPackageFamilyName(pid);
        return executablePath is not null || packageFamilyName is not null;
    }
}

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
    private readonly IWindowProcessSystemProbe _probe;
    private readonly ConcurrentDictionary<string, string?> _fileDescriptionCache = new(StringComparer.OrdinalIgnoreCase);

    public WindowProcessResolver()
        : this(new RealWin32WindowProcessSystemProbe())
    {
    }

    internal WindowProcessResolver(IWindowProcessSystemProbe probe)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    public ForegroundAppInfo? ResolveForegroundApp()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        return ResolveFromWindow(hwnd);
    }

    public ForegroundAppInfo? ResolveFromWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !_probe.IsValidWindow(hwnd))
            return null;

        var pid = _probe.GetWindowProcessId(hwnd);
        if (pid == 0 || pid == (uint)_ownProcessId)
            return null;

        _ = _probe.TryGetProcessIdentity(pid, out var rawPath, out var initialPfn);
        var normalizedPath = AppIdentityHelper.NormalizeExecutablePath(rawPath);
        var exeName = ExtractSafeFileName(normalizedPath ?? rawPath);
        var packageFamilyName = initialPfn;

        // UWP apps run inside ApplicationFrameHost.exe; resolve the real hosted CoreWindow child PID.
        if (string.Equals(exeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            var childPid = _probe.ResolveUwpChildProcessId(hwnd, pid, _ownProcessId);
            if (childPid != 0 && childPid != (uint)_ownProcessId)
            {
                _ = _probe.TryGetProcessIdentity(childPid, out var childRawPath, out var childPfn);
                var childNormalizedPath = AppIdentityHelper.NormalizeExecutablePath(childRawPath);
                var childExeName = ExtractSafeFileName(childNormalizedPath ?? childRawPath);

                if (!string.IsNullOrWhiteSpace(childNormalizedPath) && !string.IsNullOrWhiteSpace(childExeName))
                {
                    pid = childPid;
                    normalizedPath = childNormalizedPath;
                    exeName = childExeName;
                    packageFamilyName = childPfn;
                }
                else
                {
                    var fallbackChildName = !string.IsNullOrWhiteSpace(childExeName)
                        ? childExeName
                        : _probe.TryGetFallbackProcessName(childPid);
                    if (!string.IsNullOrWhiteSpace(fallbackChildName))
                    {
                        pid = childPid;
                        normalizedPath = null;
                        exeName = fallbackChildName;
                        packageFamilyName = childPfn;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(exeName))
        {
            exeName = _probe.TryGetFallbackProcessName(pid);
        }

        if (string.IsNullOrWhiteSpace(exeName))
            return null;

        var normalizedExe = AppIdentityHelper.NormalizeExecutableName(exeName, normalizedPath);
        if (string.IsNullOrWhiteSpace(normalizedExe) || IgnoredExecutables.Contains(normalizedExe))
            return null;

        var identityKey = AppIdentityHelper.ComputeIdentityKey(normalizedExe, normalizedPath, packageFamilyName);
        var fileDescription = GetCachedFileDescription(normalizedPath);
        var displayName = AppCategorizer.ResolveFriendlyName(normalizedExe, fileDescription);

        return new ForegroundAppInfo(
            (int)pid,
            normalizedExe,
            displayName,
            normalizedPath,
            DateTimeOffset.UtcNow,
            identityKey,
            AppIdentityHelper.NormalizePackageFamilyName(packageFamilyName));
    }

    private static string? ExtractSafeFileName(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return null;

        var normalized = AppIdentityHelper.NormalizeExecutablePath(candidatePath);
        if (!string.IsNullOrWhiteSpace(normalized))
            return Path.GetFileName(normalized);

        return null;
    }

    private string? GetCachedFileDescription(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return null;

        if (_fileDescriptionCache.TryGetValue(exePath, out var cached))
            return cached;

        var description = _probe.GetFileDescription(exePath);
        if (_fileDescriptionCache.Count < 512)
        {
            _fileDescriptionCache.TryAdd(exePath, description);
        }

        return description;
    }

    private sealed class RealWin32WindowProcessSystemProbe : IWindowProcessSystemProbe
    {
        public bool IsValidWindow(IntPtr hwnd) => NativeMethods.IsWindow(hwnd);

        public uint GetWindowProcessId(IntPtr hwnd)
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            return pid;
        }

        public bool TryGetProcessIdentity(uint pid, out string? executablePath, out string? packageFamilyName)
        {
            executablePath = null;
            packageFamilyName = null;
            var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
                return false;

            try
            {
                executablePath = QueryExecutablePathFromHandle(handle);
                packageFamilyName = QueryPackageFamilyFromHandle(handle);
                return executablePath is not null || packageFamilyName is not null;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        public string? TryGetExecutablePath(uint pid)
        {
            var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
                return null;

            try
            {
                return QueryExecutablePathFromHandle(handle);
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        public string? TryGetPackageFamilyName(uint pid)
        {
            var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
                return null;

            try
            {
                return QueryPackageFamilyFromHandle(handle);
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        private static string? QueryExecutablePathFromHandle(IntPtr handle)
        {
            var buffer = new char[2048];
            var size = (uint)buffer.Length;
            if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0)
            {
                return new string(buffer, 0, (int)size);
            }
            return null;
        }

        private static string? QueryPackageFamilyFromHandle(IntPtr handle)
        {
            const int errorSuccess = 0;
            const int errorInsufficientBuffer = 122;

            try
            {
                uint length = 130;
                var buffer = new char[length];
                var rc = NativeMethods.GetPackageFamilyName(handle, ref length, buffer);
                if (rc == errorInsufficientBuffer && length > 0 && length <= 512)
                {
                    buffer = new char[length];
                    rc = NativeMethods.GetPackageFamilyName(handle, ref length, buffer);
                }

                if (rc == errorSuccess && length > 1)
                {
                    var trimmedLen = (int)length;
                    while (trimmedLen > 0 && buffer[trimmedLen - 1] == '\0')
                        trimmedLen--;

                    return trimmedLen > 0 ? new string(buffer, 0, trimmedLen) : null;
                }

                return null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
        }

        public string? TryGetFallbackProcessName(uint pid)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                return string.IsNullOrWhiteSpace(proc.ProcessName) ? null : proc.ProcessName + ".exe";
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("Tracking", "ProcessLookup", $"Fallback process lookup failed for PID {pid}", ex);
                return null;
            }
        }

        public uint ResolveUwpChildProcessId(IntPtr parentHwnd, uint hostPid, int ownProcessId)
        {
            uint coreWindowPid = 0;
            uint firstOtherPid = 0;
            var classBuf = new char[128];

            NativeMethods.EnumChildWindows(parentHwnd, (childHwnd, lParam) =>
            {
                _ = NativeMethods.GetWindowThreadProcessId(childHwnd, out var childPid);
                if (childPid == 0 || childPid == hostPid || childPid == (uint)ownProcessId)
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

        public string? GetFileDescription(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return null;

            // Avoid outbound SMB/NTLM name resolution on remote UNC shares.
            if (exePath.StartsWith(@"\\", StringComparison.Ordinal))
                return null;

            try
            {
                if (File.Exists(exePath))
                {
                    var info = FileVersionInfo.GetVersionInfo(exePath);
                    return !string.IsNullOrWhiteSpace(info.FileDescription)
                        ? info.FileDescription
                        : info.ProductName;
                }
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("Tracking", "VersionInfo", $"Failed reading version info for '{Path.GetFileName(exePath)}'", ex);
            }

            return null;
        }
    }
}
