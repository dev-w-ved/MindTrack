using System.Runtime.InteropServices;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.Tracking.ForegroundMonitor;

/// <summary>
/// Hosts a lightweight dedicated Win32 message loop for event-driven foreground hooks,
/// Windows session lock/unlock notifications, and power suspend/resume events with zero polling CPU.
/// </summary>
public sealed class Win32EventHost : IForegroundMonitor, ISystemEventMonitor
{
    private readonly WindowProcessResolver _resolver;
    private readonly object _lifecycleLock = new();
    private readonly string _windowClassName = $"MindTrackEventHost_{Guid.NewGuid():N}";

    private Thread? _messageThread;
    private ManualResetEventSlim? _readySignal;
    private IntPtr _hwnd;
    private IntPtr _winEventHook;
    private bool _wtsRegistered;
    private bool _started;
    private bool _disposed;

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

    public ForegroundAppInfo? GetCurrentForegroundApp() => _resolver.ResolveForegroundApp();

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _started)
                return;

            _readySignal = new ManualResetEventSlim(false);
            _messageThread = new Thread(RunMessageLoop)
            {
                IsBackground = true,
                Name = "MindTrack.Win32EventLoop"
            };
            _messageThread.SetApartmentState(ApartmentState.STA);
            _messageThread.Start();
            _readySignal.Wait(TimeSpan.FromSeconds(5));
            _readySignal.Dispose();
            _readySignal = null;
            _started = true;
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;
        IntPtr hwndToClose;

        lock (_lifecycleLock)
        {
            if (!_started)
                return;

            _started = false;
            hwndToClose = _hwnd;
            threadToJoin = _messageThread;
        }

        if (hwndToClose != IntPtr.Zero)
        {
            NativeMethods.PostMessage(hwndToClose, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        threadToJoin?.Join(TimeSpan.FromSeconds(3));
    }

    private void RunMessageLoop()
    {
        var hInstance = NativeMethods.GetModuleHandle(null);
        _wndProcDelegate = WndProc;
        _winEventDelegate = OnWinEvent;

        try
        {
            var wndClass = new NativeMethods.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = hInstance,
                lpszClassName = _windowClassName
            };

            if (NativeMethods.RegisterClassEx(ref wndClass) != 0)
            {
                _hwnd = NativeMethods.CreateWindowEx(
                    NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE,
                    _windowClassName,
                    "MindTrackEventHost",
                    NativeMethods.WS_OVERLAPPED,
                    0, 0, 0, 0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (_hwnd != IntPtr.Zero)
                {
                    _wtsRegistered = NativeMethods.WTSRegisterSessionNotification(_hwnd, NativeMethods.NOTIFY_FOR_THIS_SESSION);
                }
            }

            _winEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }
        finally
        {
            _readySignal?.Set();
        }

        while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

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

        NativeMethods.UnregisterClass(_windowClassName, hInstance);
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
        if (eventType != NativeMethods.EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero)
            return;

        var info = _resolver.ResolveFromWindow(hwnd);
        ForegroundChanged?.Invoke(this, info);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_WTSSESSION_CHANGE:
                var code = wParam.ToInt32();
                if (code is NativeMethods.WTS_SESSION_LOCK or NativeMethods.WTS_CONSOLE_DISCONNECT or NativeMethods.WTS_REMOTE_DISCONNECT)
                {
                    SessionLockChanged?.Invoke(this, true);
                }
                else if (code is NativeMethods.WTS_SESSION_UNLOCK or NativeMethods.WTS_CONSOLE_CONNECT or NativeMethods.WTS_REMOTE_CONNECT)
                {
                    SessionLockChanged?.Invoke(this, false);
                }
                break;

            case NativeMethods.WM_POWERBROADCAST:
                var powerCode = wParam.ToInt32();
                if (powerCode == NativeMethods.PBT_APMSUSPEND)
                {
                    PowerStateChanged?.Invoke(this, true);
                }
                else if (powerCode is NativeMethods.PBT_APMRESUMESUSPEND or NativeMethods.PBT_APMRESUMEAUTOMATIC)
                {
                    PowerStateChanged?.Invoke(this, false);
                }
                break;

            case NativeMethods.WM_CLOSE:
                NativeMethods.DestroyWindow(hWnd);
                return IntPtr.Zero;

            case NativeMethods.WM_DESTROY:
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
    }
}
