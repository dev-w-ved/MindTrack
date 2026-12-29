using System.Diagnostics;
using System.Runtime.InteropServices;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Services;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.IdleDetection;

internal interface IIdleSystemProbe
{
    bool TryGetTimeSinceLastInput(out TimeSpan elapsed);
    long GetMonotonicTicks();
    bool TryGetNotificationState(out NativeMethods.QUERY_USER_NOTIFICATION_STATE state);
    bool TryGetForegroundWindowMetrics(out ForegroundWindowMetrics metrics);
    bool IsForegroundAudioPlaying(int foregroundPid, string? foregroundExe);
    bool IsControllerRecentlyActive(TimeSpan threshold, out bool physicallyMovedRecently);
}

internal readonly record struct ForegroundWindowMetrics(
    string? ClassName,
    NativeMethods.RECT WindowRect,
    NativeMethods.RECT MonitorRect,
    bool IsZoomed,
    ulong Style);

public sealed class Win32IdleDetector : IIdleDetector
{
    public static readonly TimeSpan DefaultMaxMediaGraceDuration = TimeSpan.FromHours(3);
    private const float ActiveAudioPeakThreshold = 0.0005f;
    private const short ThumbstickDeadzone = 8000;

    private readonly IIdleSystemProbe _probe;
    private readonly TimeSpan _maxMediaGraceDuration;

    public Win32IdleDetector()
        : this(DefaultMaxMediaGraceDuration)
    {
    }

    public Win32IdleDetector(TimeSpan maxMediaGraceDuration)
        : this(new RealWin32IdleSystemProbe(), maxMediaGraceDuration)
    {
    }

    internal Win32IdleDetector(IIdleSystemProbe probe, TimeSpan? maxMediaGraceDuration = null)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        var grace = maxMediaGraceDuration ?? DefaultMaxMediaGraceDuration;
        _maxMediaGraceDuration = grace > TimeSpan.Zero ? grace : DefaultMaxMediaGraceDuration;
    }

    public TimeSpan GetTimeSinceLastInput() =>
        _probe.TryGetTimeSinceLastInput(out var elapsed) ? elapsed : TimeSpan.Zero;

    public bool TryGetTimeSinceLastInput(out TimeSpan elapsed) =>
        _probe.TryGetTimeSinceLastInput(out elapsed);

    public bool IsIdle(TimeSpan threshold)
    {
        return IsIdle(threshold, keepActiveDuringMedia: true, foregroundPid: 0, foregroundExe: null);
    }

    public bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe)
    {
        return EvaluateIdle(threshold, keepActiveDuringMedia, foregroundPid, foregroundExe).IsIdle;
    }

    public IdleEvaluation EvaluateIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe)
    {
        if (!_probe.TryGetTimeSinceLastInput(out var inputIdle))
            return new IdleEvaluation(false, TimeSpan.Zero, false, MeasurementUnavailable: true);

        if (threshold <= TimeSpan.Zero)
            return new IdleEvaluation(false, inputIdle, false);

        if (!keepActiveDuringMedia)
            return new IdleEvaluation(inputIdle >= threshold, inputIdle, false);

        // Track gamepad packet changes continuously so switching from keyboard to controller has zero idle gap.
        var controllerRecentlyActive = _probe.IsControllerRecentlyActive(threshold, out var controllerPhysicalInput);
        if (inputIdle < threshold || controllerPhysicalInput)
            return new IdleEvaluation(false, inputIdle, false);

        if (controllerRecentlyActive)
            return new IdleEvaluation(false, inputIdle, true);

        // Enforce an upper limit on continuous media/fullscreen grace without physical input.
        if (inputIdle >= _maxMediaGraceDuration)
            return new IdleEvaluation(true, inputIdle, false);

        if (IsFullscreenOrPresentationActive())
            return new IdleEvaluation(false, inputIdle, true);

        if (_probe.IsForegroundAudioPlaying(foregroundPid, foregroundExe))
            return new IdleEvaluation(false, inputIdle, true);

        return new IdleEvaluation(true, inputIdle, false);
    }

    /// <summary>
    /// Computes elapsed milliseconds between two 32-bit tick counts cleanly across 49.7-day wraparound.
    /// </summary>
    public static uint ComputeElapsedMilliseconds(uint currentTickCount, uint lastInputTickCount)
    {
        return unchecked(currentTickCount - lastInputTickCount);
    }

    private bool IsFullscreenOrPresentationActive()
    {
        try
        {
            if (_probe.TryGetNotificationState(out var state) &&
                state is NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY
                    or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                    or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "NotificationStateCheck", "Failed querying notification state.", ex);
        }

        try
        {
            if (!_probe.TryGetForegroundWindowMetrics(out var m))
                return false;

            if (m.ClassName is "Progman" or "WorkerW" or "Shell_TrayWnd")
                return false;

            // Maximized standard windows (with caption) on auto-hide taskbar or secondary monitors are NOT fullscreen.
            if (m.IsZoomed && (m.Style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION)
                return false;

            return m.WindowRect.Left <= m.MonitorRect.Left &&
                   m.WindowRect.Top <= m.MonitorRect.Top &&
                   m.WindowRect.Right >= m.MonitorRect.Right &&
                   m.WindowRect.Bottom >= m.MonitorRect.Bottom;
        }
        catch
        {
            return false;
        }
    }

    private sealed class RealWin32IdleSystemProbe : IIdleSystemProbe
    {
        private readonly object _controllerSync = new();
        private readonly uint[] _lastControllerPacket = new uint[4];
        private readonly bool[] _controllerSeen = new bool[4];
        private long? _lastControllerActivityTicks;
        private bool _xinputUnavailable;
        private bool _audioProbeErrorLogged;
        private long _lastInputProbeErrorMono;

        public bool TryGetTimeSinceLastInput(out TimeSpan elapsed)
        {
            var lii = new NativeMethods.LASTINPUTINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>()
            };

            if (!NativeMethods.GetLastInputInfo(ref lii))
            {
                var err = Marshal.GetLastWin32Error();
                var nowMono = Stopwatch.GetTimestamp();
                var prevMono = Volatile.Read(ref _lastInputProbeErrorMono);
                if (prevMono == 0 || Stopwatch.GetElapsedTime(prevMono, nowMono) >= TimeSpan.FromMinutes(5))
                {
                    Volatile.Write(ref _lastInputProbeErrorMono, nowMono);
                    MindTrackLogger.Warning("Tracking", "LastInputProbe", $"GetLastInputInfo failed (Win32 error 0x{err:X}); marking input signal unavailable.");
                }
                elapsed = TimeSpan.Zero;
                return false;
            }

            var nowTick = NativeMethods.GetTickCount();
            var elapsedMs = ComputeElapsedMilliseconds(nowTick, lii.dwTime);
            elapsed = TimeSpan.FromMilliseconds(elapsedMs);
            return true;
        }

        public long GetMonotonicTicks() => Stopwatch.GetTimestamp();

        public bool TryGetNotificationState(out NativeMethods.QUERY_USER_NOTIFICATION_STATE state)
        {
            return NativeMethods.SHQueryUserNotificationState(out state) == 0;
        }

        public bool TryGetForegroundWindowMetrics(out ForegroundWindowMetrics metrics)
        {
            metrics = default;
            var hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return false;

            string? className = null;
            var classBuf = new char[64];
            var classLen = NativeMethods.GetClassName(hwnd, classBuf, classBuf.Length);
            if (classLen > 0)
            {
                className = new string(classBuf, 0, classLen);
            }

            if (!NativeMethods.GetWindowRect(hwnd, out var winRect))
                return false;

            var hMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (hMonitor == IntPtr.Zero)
                return false;

            var monitorInfo = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            if (!NativeMethods.GetMonitorInfo(hMonitor, ref monitorInfo))
                return false;

            var isZoomed = NativeMethods.IsZoomed(hwnd);
            var style = NativeMethods.GetWindowStyle(hwnd);
            metrics = new ForegroundWindowMetrics(className, winRect, monitorInfo.rcMonitor, isZoomed, style);
            return true;
        }

        public bool IsControllerRecentlyActive(TimeSpan threshold, out bool physicallyMovedRecently)
        {
            physicallyMovedRecently = false;
            if (_xinputUnavailable)
                return false;

            lock (_controllerSync)
            {
                var nowTicks = Stopwatch.GetTimestamp();
                var movedNow = false;

                for (uint slot = 0; slot < 4; slot++)
                {
                    try
                    {
                        if (NativeMethods.XInputGetState(slot, out var state) != NativeMethods.XINPUT_ERROR_SUCCESS)
                        {
                            _controllerSeen[slot] = false;
                            continue;
                        }

                        if (!_controllerSeen[slot])
                        {
                            _controllerSeen[slot] = true;
                            _lastControllerPacket[slot] = state.dwPacketNumber;
                            if (HasActiveControllerDeflection(state.Gamepad))
                                movedNow = true;
                        }
                        else if (state.dwPacketNumber != _lastControllerPacket[slot])
                        {
                            _lastControllerPacket[slot] = state.dwPacketNumber;
                            movedNow = true;
                        }
                    }
                    catch (DllNotFoundException)
                    {
                        _xinputUnavailable = true;
                        return false;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        _xinputUnavailable = true;
                        return false;
                    }
                }

                if (movedNow)
                {
                    _lastControllerActivityTicks = nowTicks;
                    physicallyMovedRecently = true;
                    return true;
                }

                if (_lastControllerActivityTicks is long lastTicks)
                {
                    return Stopwatch.GetElapsedTime(lastTicks, nowTicks) < threshold;
                }

                return false;
            }
        }

        private static bool HasActiveControllerDeflection(NativeMethods.XINPUT_GAMEPAD pad) =>
            pad.wButtons != 0 ||
            pad.bLeftTrigger > 30 ||
            pad.bRightTrigger > 30 ||
            Math.Abs((int)pad.sThumbLX) > ThumbstickDeadzone ||
            Math.Abs((int)pad.sThumbLY) > ThumbstickDeadzone ||
            Math.Abs((int)pad.sThumbRX) > ThumbstickDeadzone ||
            Math.Abs((int)pad.sThumbRY) > ThumbstickDeadzone;

        public bool IsForegroundAudioPlaying(int foregroundPid, string? foregroundExe)
        {
            if (foregroundPid <= 0 && string.IsNullOrWhiteSpace(foregroundExe))
                return false;

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioSessionManager2? sessionManager = null;
            IAudioSessionEnumerator? sessionEnum = null;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null)
                    return false;

                var iidSessionMgr = typeof(IAudioSessionManager2).GUID;
                if (device.Activate(ref iidSessionMgr, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out var mgrObj) != 0 || mgrObj is null)
                    return false;

                sessionManager = (IAudioSessionManager2)mgrObj;
                if (sessionManager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null)
                    return false;

                if (sessionEnum.GetCount(out var count) != 0 || count <= 0)
                    return false;

                for (var i = 0; i < count; i++)
                {
                    IAudioSessionControl? control = null;
                    try
                    {
                        if (sessionEnum.GetSession(i, out control) != 0 || control is null)
                            continue;

                        if (control.GetState(out var sessionState) != 0 || sessionState != 1 /* AudioSessionStateActive */)
                            continue;

                        var matchesForeground = false;
                        if (control is IAudioSessionControl2 control2)
                        {
                            if (control2.IsSystemSoundsSession() == 0) // S_OK means system sounds
                                continue;

                            if (control2.GetProcessId(out var sessionPid) == 0 && sessionPid > 0)
                            {
                                if (foregroundPid > 0 && sessionPid == (uint)foregroundPid)
                                {
                                    matchesForeground = string.IsNullOrWhiteSpace(foregroundExe) ||
                                                        ProcessMatchesExecutableName((int)sessionPid, foregroundExe);
                                }
                                else if (!string.IsNullOrWhiteSpace(foregroundExe))
                                {
                                    matchesForeground = ProcessMatchesExecutableName((int)sessionPid, foregroundExe);
                                }
                            }
                        }

                        if (!matchesForeground)
                            continue;

                        if (control is IAudioMeterInformation meter &&
                            meter.GetPeakValue(out var peak) == 0 &&
                            peak > ActiveAudioPeakThreshold)
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        if (control is not null && Marshal.IsComObject(control))
                            Marshal.ReleaseComObject(control);
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                if (!_audioProbeErrorLogged)
                {
                    _audioProbeErrorLogged = true;
                    MindTrackLogger.Warning("Tracking", "AudioIdleProbe", "WASAPI foreground audio probe unavailable in current environment.", ex);
                }
                return false;
            }
            finally
            {
                if (sessionEnum is not null && Marshal.IsComObject(sessionEnum))
                    Marshal.ReleaseComObject(sessionEnum);
                if (sessionManager is not null && Marshal.IsComObject(sessionManager))
                    Marshal.ReleaseComObject(sessionManager);
                if (device is not null && Marshal.IsComObject(device))
                    Marshal.ReleaseComObject(device);
                if (enumerator is not null && Marshal.IsComObject(enumerator))
                    Marshal.ReleaseComObject(enumerator);
            }
        }
    }

    private static bool ProcessMatchesExecutableName(int pid, string targetExeName)
    {
        if (pid <= 0 || string.IsNullOrWhiteSpace(targetExeName))
            return false;

        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var buffer = new char[2048];
                var size = (uint)buffer.Length;
                if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0)
                {
                    var fullPath = new string(buffer, 0, (int)size);
                    var fileName = System.IO.Path.GetFileName(fullPath);
                    return string.Equals(fileName, targetExeName, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            var candidate = proc.ProcessName + ".exe";
            return string.Equals(candidate, targetExeName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, int streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam([MarshalAs(UnmanagedType.LPStruct)] Guid overrideValue, [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
    }

    [ComImport]
    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // Base IAudioSessionControl slots 0..8
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam([MarshalAs(UnmanagedType.LPStruct)] Guid overrideValue, [MarshalAs(UnmanagedType.LPStruct)] Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2 slots 9..13
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
    }
}
