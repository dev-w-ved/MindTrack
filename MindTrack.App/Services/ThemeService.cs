using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MindTrack.Core.Models;

namespace MindTrack.App.Services;

public sealed class ThemeService
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public AppThemeMode CurrentTheme { get; private set; } = AppThemeMode.Dark;

    public event EventHandler<AppThemeMode>? ThemeChanged;

    public void ApplyTheme(AppThemeMode mode)
    {
        CurrentTheme = mode;
        var app = Application.Current;
        if (app is null)
            return;

        var uri = mode == AppThemeMode.Dark
            ? new Uri("/MindTrack;component/Themes/DarkTheme.xaml", UriKind.Relative)
            : new Uri("/MindTrack;component/Themes/LightTheme.xaml", UriKind.Relative);

        var merged = app.Resources.MergedDictionaries;
        var existingTheme = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = uri };
        if (existingTheme is not null)
        {
            var index = merged.IndexOf(existingTheme);
            merged[index] = newDict;
        }
        else
        {
            merged.Insert(0, newDict);
        }

        foreach (Window window in app.Windows)
        {
            ApplyWindowChromeTheme(window, mode);
        }

        ThemeChanged?.Invoke(this, mode);
    }

    public static void ApplyWindowChromeTheme(Window window, AppThemeMode mode)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var useDark = mode == AppThemeMode.Dark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
    }
}
