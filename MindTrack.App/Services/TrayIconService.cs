using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Services;

namespace MindTrack.App.Services;

/// <summary>
/// Lightweight Win32 Shell_NotifyIconW system tray integration with a themed WPF ContextMenu.
/// Avoids System.Windows.Forms runtime overhead while supporting Windows 10/11 DPI and themes.
/// </summary>
public sealed class TrayIconService : INotificationService, IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 42;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const int NIIF_INFO = 0x00000001;
    private const int NIIF_WARNING = 0x00000002;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_DEFAULTSIZE = 0x00000040;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    private HwndSource? _messageWindow;
    private IntPtr _hIcon;
    private string? _tempIconPath;
    private bool _added;
    private bool _disposed;

    private ContextMenu? _contextMenu;
    private MenuItem? _todayHeaderItem;
    private MenuItem? _pauseResumeItem;

    public event EventHandler? OpenRequested;
    public event EventHandler? StartFocusRequested;
    public event EventHandler? PauseResumeRequested;
    public event EventHandler? ViewScreenTimeRequested;
    public event EventHandler? ExitRequested;

    public void Initialize(string initialTooltip = "TYME — Tracking Active")
    {
        if (_added || _disposed)
            return;

        var parameters = new HwndSourceParameters("TymeTrayHost")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

        _hIcon = LoadTrayIconHandle();
        BuildContextMenu();

        _lastTooltip = string.IsNullOrWhiteSpace(initialTooltip) ? BrandInfo.ProductName : initialTooltip;
        var nid = CreateNotifyData(_lastTooltip);
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        _added = Shell_NotifyIcon(NIM_ADD, ref nid);
    }

    private uint _taskbarCreatedMsg;
    private string _lastTooltip = BrandInfo.ProductName;

    public void UpdateStatus(string tooltip, string todaySummaryText, bool isPaused)
    {
        if (_disposed)
            return;

        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            _lastTooltip = tooltip;
        }

        if (_todayHeaderItem is not null)
        {
            _todayHeaderItem.Header = $"Today: {todaySummaryText}";
        }

        if (_pauseResumeItem is not null)
        {
            _pauseResumeItem.Header = isPaused ? "Resume Tracking" : "Pause Tracking";
        }

        if (!_added || _messageWindow is null)
            return;

        var nid = CreateNotifyData(tooltip);
        nid.uFlags = NIF_TIP;
        Shell_NotifyIcon(NIM_MODIFY, ref nid);
    }

    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        if (_disposed || !_added || _messageWindow is null)
            return;

        void SendBalloon()
        {
            if (_disposed || !_added || _messageWindow is null)
                return;

            var safeTitle = title.Length > 60 ? title[..60] : title;
            var safeMsg = message.Length > 240 ? message[..240] : message;

            var nid = CreateNotifyData(string.Empty);
            nid.uFlags = NIF_INFO;
            nid.szInfoTitle = safeTitle;
            nid.szInfo = safeMsg;
            nid.dwInfoFlags = isWarning ? NIIF_WARNING : NIIF_INFO;
            Shell_NotifyIcon(NIM_MODIFY, ref nid);
        }

        if (Application.Current?.Dispatcher.CheckAccess() == true)
        {
            SendBalloon();
        }
        else
        {
            Application.Current?.Dispatcher.BeginInvoke((Action)SendBalloon);
        }
    }

    private void BuildContextMenu()
    {
        _todayHeaderItem = new MenuItem
        {
            Header = "Today: 0m active",
            IsEnabled = false
        };

        var openItem = new MenuItem { Header = $"Open {BrandInfo.ProductName}" };
        openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        var focusItem = new MenuItem { Header = "Start Focus Mode" };
        focusItem.Click += (_, _) => StartFocusRequested?.Invoke(this, EventArgs.Empty);

        _pauseResumeItem = new MenuItem { Header = "Pause Tracking" };
        _pauseResumeItem.Click += (_, _) => PauseResumeRequested?.Invoke(this, EventArgs.Empty);

        var viewTimeItem = new MenuItem { Header = "View Today's Screen Time" };
        viewTimeItem.Click += (_, _) => ViewScreenTimeRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new MenuItem { Header = "Exit Application" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _contextMenu = new ContextMenu();
        _contextMenu.Items.Add(_todayHeaderItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(openItem);
        _contextMenu.Items.Add(viewTimeItem);
        _contextMenu.Items.Add(focusItem);
        _contextMenu.Items.Add(_pauseResumeItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(exitItem);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg && !_disposed && _messageWindow is not null)
        {
            var nid = CreateNotifyData(_lastTooltip);
            nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            _added = Shell_NotifyIcon(NIM_ADD, ref nid);
            if (_added)
            {
                MindTrackLogger.Info("Tray", "TaskbarCreated", "Re-registered system tray icon after Explorer restart.");
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            var mouseEvent = lParam.ToInt32() & 0xFFFF;
            if (mouseEvent is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (mouseEvent is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_contextMenu is null || _messageWindow is null)
            return;

        SetForegroundWindow(_messageWindow.Handle);
        _contextMenu.PlacementTarget = null;
        _contextMenu.IsOpen = true;
    }

    private IntPtr LoadTrayIconHandle()
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/tyme-tray.ico"));
            if (streamInfo is not null)
            {
                var baseDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
                if (string.IsNullOrWhiteSpace(baseDir))
                    baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindTrack");

                var cacheDir = Path.Combine(baseDir, "cache");
                Directory.CreateDirectory(cacheDir);
                CleanupStaleTrayIconFiles(cacheDir);

                _tempIconPath = Path.Combine(cacheDir, $"tyme_tray_{Guid.NewGuid():N}.ico");
                using (var fs = new FileStream(_tempIconPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    streamInfo.Stream.CopyTo(fs);
                }

                var icon = LoadImage(IntPtr.Zero, _tempIconPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
                if (icon != IntPtr.Zero)
                    return icon;
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Tray", "IconLoad", "Could not load embedded tray icon resource; falling back to executable icon.", ex);
        }

        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            return LoadImage(IntPtr.Zero, exePath, IMAGE_ICON, 16, 16, LR_DEFAULTSIZE);
        }

        return IntPtr.Zero;
    }

    private NOTIFYICONDATA CreateNotifyData(string tooltip)
    {
        var tip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        return new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _messageWindow?.Handle ?? IntPtr.Zero,
            uID = 1,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = tip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_added && _messageWindow is not null)
        {
            var nid = CreateNotifyData(string.Empty);
            Shell_NotifyIcon(NIM_DELETE, ref nid);
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (!string.IsNullOrWhiteSpace(_tempIconPath) && File.Exists(_tempIconPath))
        {
            try { File.Delete(_tempIconPath); }
        catch (Exception ex) { MindTrackLogger.Warning("Tray", "TempCleanup", "Could not remove temporary tray icon file.", ex); }
        }

        _messageWindow?.RemoveHook(WndProc);
        _messageWindow?.Dispose();
        _messageWindow = null;
    }

    private static void CleanupStaleTrayIconFiles(string cacheDir)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var file in Directory.EnumerateFiles(cacheDir, "tyme_tray_*.ico"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // Ignore files held open by another process.
                }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }
}
