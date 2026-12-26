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
    private bool _initSucceeded;
    private string? _initError;
    private volatile bool _stopping;
    private bool _started;
    private bool _disposed;
    private long _sessionGeneration;

    // Keep delegates rooted for the lifetime of native hooks to prevent GC collection.
    private NativeMethods.WinEventDelegate? _winEventDelegate;
    private NativeMethods.WndProcDelegate? _wndProcDelegate;

    public Win32EventHost(WindowProcessResolver resolver)
    {
        _resolver = resolver;
    }

    public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
    public event EventHandler<bool>? SessionLockChanged;
    public event EventHandler<bool>? PowerStateChanged;
    public event EventHandler<string>? HookFaulted;

    public bool IsHookActive
    {
        get { lock (_lifecycleLock) return _started && _initSucceeded && !_stopping && _winEventHook != IntPtr.Zero; }
    }

    public string? LastError
    {
        get { lock (_lifecycleLock) return _initError; }
    }

    public ForegroundAppInfo? GetCurrentForegroundApp() => _resolver.ResolveForegroundApp();

    public void Start()
    {
        if (!TryStart(out var error))
        {
            throw new InvalidOperationException(error ?? "Failed to initialize Win32 event hook.");
        }
    }

    public bool TryStart(out string? error)
    {
        HandshakeState handshake;
        long generation;
        Thread thread;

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

            // Ensure any dead previous thread/resources from an unexpected loop exit are scrubbed first.
            if (_messageThread is not null)
            {
                _stopping = true;
                CleanupThreadUnsafe();
            }

            _stopping = false;
            _initSucceeded = false;
            _initError = null;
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
        try
        {
            var signaled = handshake.Event.Wait(TimeSpan.FromSeconds(5));

            lock (_lifecycleLock)
            {
                // Dispose / Stop could have raced while waiting for handshake.
                if (_disposed || _stopping || generation != _sessionGeneration)
                {
                    CleanupThreadUnsafe();
                    error = "Win32 event host stopped during initialization.";
                    return false;
                }

                if (!signaled)
                {
                    _initError = "Timed out waiting for Win32 message loop startup.";
                    MindTrackLogger.Error("Tracking", "Win32Hook", _initError);
                    _stopping = true;
                    CleanupThreadUnsafe();
                    _started = false;
                    _initSucceeded = false;
                    error = _initError;
                    faultToRaise = error;
                    return false;
                }

                if (!_initSucceeded)
                {
                    error = _initError ?? "Win32 event hook initialization failed.";
                    MindTrackLogger.Error("Tracking", "Win32Hook", error);
                    _stopping = true;
                    CleanupThreadUnsafe();
                    _started = false;
                    faultToRaise = error;
                    return false;
                }

                _started = true;
                error = null;
                MindTrackLogger.Info("Tracking", "Win32Hook", "Win32 foreground hook and system event window initialized.");
                return true;
            }
        }
        finally
        {
            handshake.Release();
            if (faultToRaise is not null)
            {
                HookFaulted?.Invoke(this, faultToRaise);
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (!_started && _messageThread is null)
                return;

            _stopping = true;
            _started = false;
            CleanupThreadUnsafe();
        }
    }

    private void CleanupThreadUnsafe()
    {
        var hwndToStop = _hwnd;
        var threadId = _nativeThreadId;
        var threadToJoin = _messageThread;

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
            if (!threadToJoin.Join(TimeSpan.FromSeconds(3)))
            {
                var latestHwnd = _hwnd;
                var latestTid = _nativeThreadId != 0 ? _nativeThreadId : threadId;
                if (latestHwnd != IntPtr.Zero)
                {
                    NativeMethods.PostMessage(latestHwnd, NativeMethods.WM_APP_STOP, IntPtr.Zero, IntPtr.Zero);
                }
                if (latestTid != 0)
                {
                    NativeMethods.PostThreadMessage(latestTid, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }
                threadToJoin.Join(TimeSpan.FromSeconds(1));
            }
        }

        if (threadToJoin is null || !threadToJoin.IsAlive)
        {
            _messageThread = null;
            _nativeThreadId = 0;
            _initSucceeded = false;
        }
    }

    private void RunMessageLoop(HandshakeState handshake, long generation)
    {
        var hInstance = NativeMethods.GetModuleHandle(null);
        var wndProc = new NativeMethods.WndProcDelegate(WndProc);
        var winEvent = new NativeMethods.WinEventDelegate(OnWinEvent);
        var initOk = false;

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

                var hook = NativeMethods.SetWinEventHook(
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
                    _initError = err != 0
                        ? $"SetWinEventHook(EVENT_SYSTEM_FOREGROUND) returned NULL: {new Win32Exception(err).Message} (0x{err:X})"
                        : "SetWinEventHook(EVENT_SYSTEM_FOREGROUND) returned NULL.";
                    return;
                }
                _winEventHook = hook;

                initOk = true;
                _initSucceeded = true;
            }
            finally
            {
                handshake.Event.Set();
                handshake.Release();
            }

            if (initOk && !_stopping && !_disposed)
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
                    unexpectedTermination = initOk && !_stopping && !_disposed;
                    _initSucceeded = false;
                    _started = false;
                    if (_messageThread?.ManagedThreadId == Thread.CurrentThread.ManagedThreadId && unexpectedTermination)
                    {
                        _messageThread = null;
                    }
                    _nativeThreadId = 0;
                    _winEventDelegate = null;
                    _wndProcDelegate = null;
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

    private void CleanupNativeResourcesOnLoopThread()
    {
        if (_winEventHook != IntPtr.Zero)
        {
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

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _stopping = true;
            _started = false;
            CleanupThreadUnsafe();
        }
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
