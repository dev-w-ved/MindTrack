using System.ComponentModel;
using System.Runtime.InteropServices;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.ForegroundMonitor;

/// <summary>
/// Hosts a lightweight dedicated Win32 message loop for event-driven foreground hooks,
/// Windows session lock/unlock notifications, and power suspend/resume events with verified startup handshake.
/// Never joins the native message thread while holding <see cref="_lifecycleLock"/>, and keeps system
/// session/power notifications active even if the foreground WinEvent hook fails to register.
/// </summary>
public sealed class Win32EventHost : IForegroundMonitor, ISystemEventMonitor
{
    private readonly WindowProcessResolver _resolver;
    private readonly object _lifecycleLock = new();
    private readonly string _windowClassName = $"MindTrackEventHost_{Guid.NewGuid():N}";

    private Thread? _messageThread;
    private IntPtr _hwnd;
    private IntPtr _winEventHook;
    private IntPtr _hInstance;
    private ushort _classAtom;
    private uint _nativeThreadId;
    private bool _wtsRegistered;
    private bool _windowReady;
    private bool _initSucceeded;
    private string? _initError;
    private string? _hookError;
    private volatile bool _stopping;
    private bool _started;
    private bool _disposed;
    private long _sessionGeneration;
    private ManualResetEventSlim? _pendingHookRecoveryEvent;

    // Keep delegates rooted for the lifetime of native hooks to prevent GC collection.
    private NativeMethods.WinEventDelegate? _winEventDelegate;
    private NativeMethods.WndProcDelegate? _wndProcDelegate;

    public Win32EventHost(WindowProcessResolver resolver)
    {
        _resolver = resolver;
    }

    internal Func<IntPtr>? InstallHookOverrideForTest { get; set; }

    public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
    public event EventHandler<bool>? SessionLockChanged;
    public event EventHandler<bool>? PowerStateChanged;
    public event EventHandler<string>? HookFaulted;

    public bool IsHookActive
    {
        get { lock (_lifecycleLock) return _started && _initSucceeded && !_stopping && _winEventHook != IntPtr.Zero; }
    }

    public bool IsSystemEventsActive
    {
        get { lock (_lifecycleLock) return _windowReady && !_stopping && _hwnd != IntPtr.Zero && _messageThread is { IsAlive: true }; }
    }

    public string? LastError
    {
        get { lock (_lifecycleLock) return _hookError ?? _initError; }
    }

    public ForegroundAppInfo? GetCurrentForegroundApp() => _resolver.ResolveForegroundApp();

    public void Start()
    {
        if (!TryStart(out var error))
        {
            throw new InvalidOperationException(error ?? "Failed to initialize Win32 event hook.");
        }
    }

    void ISystemEventMonitor.Start()
    {
        if (!TryStart(out var error) && !IsSystemEventsActive)
        {
            throw new InvalidOperationException(error ?? "Failed to initialize Win32 system event window.");
        }
    }

    public bool TryStart(out string? error)
    {
        // Fast path: if message window is already running for system events and only the WinEvent hook failed earlier,
        // attempt hook recovery directly on the existing STA loop thread without tearing down WTS/power monitoring.
        if (TryRecoverHookOnLiveLoop(out var recoveryAttempted, out var recoverySucceeded, out var recoveryError))
        {
            error = recoveryError;
            return recoverySucceeded;
        }
        _ = recoveryAttempted;

        HandshakeState handshake;
        long generation;
        Thread thread;
        Thread? previousThread = null;
        IntPtr previousHwnd = IntPtr.Zero;
        uint previousTid = 0;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                error = "Win32EventHost has been disposed.";
                return false;
            }

            if (_started && _initSucceeded && !_stopping && _winEventHook != IntPtr.Zero && _messageThread is { IsAlive: true })
            {
                error = null;
                return true;
            }

            if (_messageThread is not null)
            {
                _stopping = true;
                previousThread = _messageThread;
                previousHwnd = _hwnd;
                previousTid = _nativeThreadId;
            }
        }

        if (previousThread is not null)
        {
            SignalAndJoinThreadOutsideLock(previousThread, previousHwnd, previousTid, generationToCheck: null);
        }

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                error = "Win32EventHost has been disposed.";
                return false;
            }

            _stopping = false;
            _initSucceeded = false;
            _windowReady = false;
            _initError = null;
            _hookError = null;
            generation = ++_sessionGeneration;
            handshake = new HandshakeState();

            thread = new Thread(() => RunMessageLoop(handshake, generation))
            {
                IsBackground = true,
                Name = "MindTrack.Win32EventLoop"
            };
            thread.SetApartmentState(ApartmentState.STA);
            _messageThread = thread;
            thread.Start();
        }

        string? faultToRaise = null;
        Thread? cleanupThread = null;
        IntPtr cleanupHwnd = IntPtr.Zero;
        uint cleanupTid = 0;
        long cleanupGen = 0;
        bool hookOk;
        bool windowOk;

        try
        {
            var signaled = handshake.Event.Wait(TimeSpan.FromSeconds(5));

            lock (_lifecycleLock)
            {
                if (_disposed || _stopping || generation != _sessionGeneration)
                {
                    cleanupThread = _messageThread;
                    cleanupHwnd = _hwnd;
                    cleanupTid = _nativeThreadId;
                    cleanupGen = generation;
                    error = "Win32 event host stopped during initialization.";
                    return false;
                }

                if (!signaled)
                {
                    _initError = "Timed out waiting for Win32 message loop startup.";
                    MindTrackLogger.Error("Tracking", "Win32Hook", _initError);
                    _stopping = true;
                    _started = false;
                    _initSucceeded = false;
                    _windowReady = false;
                    cleanupThread = _messageThread;
                    cleanupHwnd = _hwnd;
                    cleanupTid = _nativeThreadId;
                    cleanupGen = generation;
                    error = _initError;
                    faultToRaise = error;
                    return false;
                }

                windowOk = _windowReady;
                hookOk = _initSucceeded && _winEventHook != IntPtr.Zero;

                if (!windowOk)
                {
                    // Full window creation failed: clean up the loop thread completely outside _lifecycleLock.
                    error = _initError ?? "Win32 message window initialization failed.";
                    MindTrackLogger.Error("Tracking", "Win32Hook", error);
                    _stopping = true;
                    _started = false;
                    cleanupThread = _messageThread;
                    cleanupHwnd = _hwnd;
                    cleanupTid = _nativeThreadId;
                    cleanupGen = generation;
                    faultToRaise = error;
                    return false;
                }

                // Message window and system lock/power notifications are active even if SetWinEventHook failed.
                _started = true;

                if (!hookOk)
                {
                    error = _hookError ?? "Win32 foreground event hook unavailable; system lock/power window remains active.";
                    MindTrackLogger.Warning("Tracking", "Win32Hook", error);
                    faultToRaise = error;
                    return false;
                }

                error = null;
                MindTrackLogger.Info("Tracking", "Win32Hook", "Win32 foreground hook and system event window initialized.");
                return true;
            }
        }
        finally
        {
            if (cleanupThread is not null)
            {
                SignalAndJoinThreadOutsideLock(cleanupThread, cleanupHwnd, cleanupTid, cleanupGen);
            }

            handshake.Release();
            if (faultToRaise is not null)
            {
                HookFaulted?.Invoke(this, faultToRaise);
            }
        }
    }

    public void Stop() => StopInternal(disposing: false);

    public void Dispose() => StopInternal(disposing: true);

    private void StopInternal(bool disposing)
    {
        Thread? threadToJoin;
        IntPtr hwndToStop;
        uint threadId;
        long stoppedGen;

        lock (_lifecycleLock)
        {
            if (disposing)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }

            if (!_started && !_windowReady && _messageThread is null && _hwnd == IntPtr.Zero)
                return;

            _stopping = true;
            _started = false;
            _initSucceeded = false;
            _windowReady = false;
            stoppedGen = _sessionGeneration;
            threadToJoin = _messageThread;
            hwndToStop = _hwnd;
            threadId = _nativeThreadId;

            if (_pendingHookRecoveryEvent is not null)
            {
                try { _pendingHookRecoveryEvent.Set(); } catch { /* ignore */ }
            }
        }

        SignalAndJoinThreadOutsideLock(threadToJoin, hwndToStop, threadId, stoppedGen);
    }

    private bool TryRecoverHookOnLiveLoop(out bool attempted, out bool succeeded, out string? error)
    {
        attempted = false;
        succeeded = false;
        error = null;

        IntPtr hwnd;
        ManualResetEventSlim? recoveryEvt;

        lock (_lifecycleLock)
        {
            if (_disposed || _stopping || !_windowReady || _hwnd == IntPtr.Zero || _messageThread is not { IsAlive: true })
                return false;

            if (_initSucceeded && _winEventHook != IntPtr.Zero)
            {
                attempted = true;
                succeeded = true;
                return true;
            }

            if (_pendingHookRecoveryEvent is not null)
            {
                error = _hookError ?? "Hook recovery already in progress.";
                attempted = true;
                succeeded = false;
                return true;
            }

            hwnd = _hwnd;
            recoveryEvt = new ManualResetEventSlim(false);
            _pendingHookRecoveryEvent = recoveryEvt;
        }

        attempted = true;
        try
        {
            if (!NativeMethods.PostMessage(hwnd, NativeMethods.WM_APP_RECOVER_HOOK, IntPtr.Zero, IntPtr.Zero))
            {
                error = "Failed posting foreground hook recovery message.";
                return true;
            }

            var signaled = recoveryEvt.Wait(TimeSpan.FromSeconds(1));
            lock (_lifecycleLock)
            {
                succeeded = signaled && _initSucceeded && _winEventHook != IntPtr.Zero && !_stopping && !_disposed;
                error = succeeded ? null : (_hookError ?? (signaled ? "Foreground hook recovery returned NULL." : "Timed out recovering Win32 foreground hook."));
                return true;
            }
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_pendingHookRecoveryEvent, recoveryEvt))
                    _pendingHookRecoveryEvent = null;
            }
            recoveryEvt.Dispose();
        }
    }

    private void SignalAndJoinThreadOutsideLock(Thread? threadToJoin, IntPtr hwndToStop, uint threadId, long? generationToCheck)
    {
        if (hwndToStop != IntPtr.Zero)
        {
            if (!NativeMethods.PostMessage(hwndToStop, NativeMethods.WM_APP_STOP, IntPtr.Zero, IntPtr.Zero) && threadId != 0)
            {
                NativeMethods.PostThreadMessage(threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        }
        else if (threadId != 0)
        {
            NativeMethods.PostThreadMessage(threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (threadToJoin is not null && threadToJoin.IsAlive && Thread.CurrentThread.ManagedThreadId != threadToJoin.ManagedThreadId)
        {
            if (!threadToJoin.Join(TimeSpan.FromSeconds(1)))
            {
                IntPtr latestHwnd = hwndToStop;
                uint latestTid = threadId;
                lock (_lifecycleLock)
                {
                    if (generationToCheck is null || generationToCheck == _sessionGeneration)
                    {
                        if (_hwnd != IntPtr.Zero) latestHwnd = _hwnd;
                        if (_nativeThreadId != 0) latestTid = _nativeThreadId;
                    }
                }

                if (latestHwnd != IntPtr.Zero)
                {
                    NativeMethods.PostMessage(latestHwnd, NativeMethods.WM_APP_STOP, IntPtr.Zero, IntPtr.Zero);
                }
                if (latestTid != 0)
                {
                    NativeMethods.PostThreadMessage(latestTid, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }

                threadToJoin.Join(TimeSpan.FromMilliseconds(500));
            }
        }

        lock (_lifecycleLock)
        {
            if ((generationToCheck is null || generationToCheck == _sessionGeneration) &&
                (threadToJoin is null || !threadToJoin.IsAlive))
            {
                _messageThread = null;
                _nativeThreadId = 0;
                _initSucceeded = false;
                _windowReady = false;
            }
        }
    }

    private void RunMessageLoop(HandshakeState handshake, long generation)
    {
        var hInstance = NativeMethods.GetModuleHandle(null);
        var wndProc = new NativeMethods.WndProcDelegate(WndProc);
        var winEvent = new NativeMethods.WinEventDelegate(OnWinEvent);
        var windowOk = false;

        lock (_lifecycleLock)
        {
            _hInstance = hInstance;
            _wndProcDelegate = wndProc;
            _winEventDelegate = winEvent;
            _nativeThreadId = NativeMethods.GetCurrentThreadId();
        }

        try
        {
            try
            {
                var wndClass = new NativeMethods.WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
                    hInstance = hInstance,
                    lpszClassName = _windowClassName
                };

                var atom = NativeMethods.RegisterClassEx(ref wndClass);
                if (atom == 0)
                {
                    var err = Marshal.GetLastWin32Error();
                    _initError = $"RegisterClassEx failed: {new Win32Exception(err).Message} (0x{err:X})";
                    return;
                }
                _classAtom = atom;

                var hwnd = NativeMethods.CreateWindowEx(
                    NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE,
                    _windowClassName,
                    "MindTrackEventHost",
                    NativeMethods.WS_OVERLAPPED,
                    0, 0, 0, 0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                {
                    var err = Marshal.GetLastWin32Error();
                    _initError = $"CreateWindowEx failed: {new Win32Exception(err).Message} (0x{err:X})";
                    return;
                }
                _hwnd = hwnd;

                _wtsRegistered = NativeMethods.WTSRegisterSessionNotification(hwnd, NativeMethods.NOTIFY_FOR_THIS_SESSION);
                if (!_wtsRegistered)
                {
                    var err = Marshal.GetLastWin32Error();
                    MindTrackLogger.Warning("Tracking", "WTS", $"WTSRegisterSessionNotification failed (0x{err:X}); session lock events may be unavailable.");
                }

                windowOk = true;
                _windowReady = true;

                TryInstallForegroundHookOnLoopThread(winEvent);
            }
            finally
            {
                handshake.Event.Set();
                handshake.Release();
            }

            if (windowOk && !_stopping && !_disposed)
            {
                while (true)
                {
                    var ret = NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0);
                    if (ret == 0)
                        break;

                    if (ret == -1)
                    {
                        var err = Marshal.GetLastWin32Error();
                        _initError = $"Win32 GetMessage failed: {new Win32Exception(err).Message} (0x{err:X})";
                        MindTrackLogger.Error("Tracking", "Win32Hook", _initError);
                        break;
                    }

                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                }
            }
        }
        finally
        {
            CleanupNativeResourcesOnLoopThread();

            var unexpectedTermination = false;
            lock (_lifecycleLock)
            {
                if (generation == _sessionGeneration)
                {
                    unexpectedTermination = windowOk && !_stopping && !_disposed;
                    _initSucceeded = false;
                    _windowReady = false;
                    _started = false;
                    if (_messageThread?.ManagedThreadId == Thread.CurrentThread.ManagedThreadId && unexpectedTermination)
                    {
                        _messageThread = null;
                    }
                    _nativeThreadId = 0;
                    _winEventDelegate = null;
                    _wndProcDelegate = null;
                }

                if (_pendingHookRecoveryEvent is not null)
                {
                    try { _pendingHookRecoveryEvent.Set(); } catch { /* ignore */ }
                }
            }

            if (unexpectedTermination)
            {
                var reason = _initError ?? "Win32 event message loop terminated unexpectedly.";
                MindTrackLogger.Error("Tracking", "Win32Hook", reason);
                HookFaulted?.Invoke(this, reason);
            }
        }
    }

    private void TryInstallForegroundHookOnLoopThread(NativeMethods.WinEventDelegate winEvent)
    {
        if (_winEventHook != IntPtr.Zero)
        {
            _initSucceeded = true;
            _hookError = null;
            return;
        }

        var hook = InstallHookOverrideForTest is not null
            ? InstallHookOverrideForTest()
            : NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                winEvent,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);

        if (hook == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            _hookError = err != 0
                ? $"SetWinEventHook(EVENT_SYSTEM_FOREGROUND) returned NULL: {new Win32Exception(err).Message} (0x{err:X})"
                : "SetWinEventHook(EVENT_SYSTEM_FOREGROUND) returned NULL.";
            _initSucceeded = false;
            return;
        }

        _winEventHook = hook;
        _hookError = null;
        _initSucceeded = true;
    }

    private void CleanupNativeResourcesOnLoopThread()
    {
        if (_winEventHook != IntPtr.Zero)
        {
            if (InstallHookOverrideForTest is null)
                NativeMethods.UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }

        if (_wtsRegistered && _hwnd != IntPtr.Zero)
        {
            NativeMethods.WTSUnRegisterSessionNotification(_hwnd);
            _wtsRegistered = false;
        }

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_classAtom != 0)
        {
            NativeMethods.UnregisterClass(_windowClassName, _hInstance);
            _classAtom = 0;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_stopping || _disposed || eventType != NativeMethods.EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero)
            return;

        try
        {
            var info = _resolver.ResolveFromWindow(hwnd);
            if (!_stopping && !_disposed)
            {
                ForegroundChanged?.Invoke(this, info);
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "WinEvent", "Error resolving foreground window event.", ex);
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case NativeMethods.WM_WTSSESSION_CHANGE:
                    if (!_stopping && !_disposed)
                    {
                        var code = wParam.ToInt32();
                        if (code is NativeMethods.WTS_SESSION_LOCK or NativeMethods.WTS_CONSOLE_DISCONNECT or NativeMethods.WTS_REMOTE_DISCONNECT)
                        {
                            SessionLockChanged?.Invoke(this, true);
                        }
                        else if (code is NativeMethods.WTS_SESSION_UNLOCK or NativeMethods.WTS_CONSOLE_CONNECT or NativeMethods.WTS_REMOTE_CONNECT)
                        {
                            SessionLockChanged?.Invoke(this, false);
                        }
                    }
                    break;

                case NativeMethods.WM_POWERBROADCAST:
                    if (!_stopping && !_disposed)
                    {
                        var powerCode = wParam.ToInt32();
                        if (powerCode == NativeMethods.PBT_APMSUSPEND)
                        {
                            PowerStateChanged?.Invoke(this, true);
                        }
                        else if (powerCode is NativeMethods.PBT_APMRESUMESUSPEND or NativeMethods.PBT_APMRESUMEAUTOMATIC)
                        {
                            PowerStateChanged?.Invoke(this, false);
                        }
                    }
                    break;

                case NativeMethods.WM_ENDSESSION:
                    if (!_stopping && !_disposed && wParam != IntPtr.Zero)
                    {
                        PowerStateChanged?.Invoke(this, true);
                    }
                    break;

                case NativeMethods.WM_TIMECHANGE:
                    TimeZoneInfo.ClearCachedData();
                    break;

                case NativeMethods.WM_APP_RECOVER_HOOK:
                    if (!_stopping && !_disposed && _winEventDelegate is not null)
                    {
                        TryInstallForegroundHookOnLoopThread(_winEventDelegate);
                    }
                    lock (_lifecycleLock)
                    {
                        try { _pendingHookRecoveryEvent?.Set(); } catch { /* ignore */ }
                    }
                    return IntPtr.Zero;

                case NativeMethods.WM_APP_STOP:
                case NativeMethods.WM_CLOSE:
                    CleanupNativeResourcesOnLoopThread();
                    NativeMethods.PostQuitMessage(0);
                    return IntPtr.Zero;

                case NativeMethods.WM_DESTROY:
                    if (_wtsRegistered && hWnd != IntPtr.Zero)
                    {
                        NativeMethods.WTSUnRegisterSessionNotification(hWnd);
                        _wtsRegistered = false;
                    }
                    _hwnd = IntPtr.Zero;
                    NativeMethods.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tracking", "WndProc", $"Unhandled exception in message handler for msg 0x{msg:X}", ex);
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private sealed class HandshakeState
    {
        private int _refCount = 2;
        public ManualResetEventSlim Event { get; } = new(false);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                Event.Dispose();
            }
        }
    }
}
