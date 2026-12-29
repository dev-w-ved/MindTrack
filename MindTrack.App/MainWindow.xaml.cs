using System.ComponentModel;
using System.Windows;
using MindTrack.App.Services;
using MindTrack.App.ViewModels;
using MindTrack.Core.Interfaces;

namespace MindTrack.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeService _themeService;
    private readonly EventHandler<Core.Models.AppThemeMode> _themeChangedHandler;
    private bool _isClosed;

    public MainWindow(
        MainViewModel viewModel,
        ThemeService themeService)
    {
        InitializeComponent();

        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && workArea.Height > 0)
        {
            if (Width > workArea.Width * 0.94)
                Width = Math.Max(MinWidth, workArea.Width * 0.94);
            if (Height > workArea.Height * 0.94)
                Height = Math.Max(MinHeight, workArea.Height * 0.94);
        }

        _viewModel = viewModel;
        _themeService = themeService;
        DataContext = _viewModel;

        _themeChangedHandler = (_, mode) => ThemeService.ApplyWindowChromeTheme(this, mode);
        _themeService.ThemeChanged += _themeChangedHandler;

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyWindowChromeTheme(this, _themeService.CurrentTheme);
            UpdateMaximizedMargin();
        };

        Activated += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
                _viewModel.SetWindowActive(true);
        };

        Deactivated += (_, _) =>
        {
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                () =>
                {
                    if (!_isClosed)
                        _viewModel.Overview.RefreshCurrentApplicationDisplay();
                });
        };

        IsVisibleChanged += (_, _) =>
        {
            _viewModel.SetWindowActive(IsVisible && WindowState != WindowState.Minimized);
        };

        StateChanged += (_, _) =>
        {
            UpdateMaximizedMargin();
            _viewModel.SetWindowActive(IsVisible && WindowState != WindowState.Minimized);
        };

        Closed += (_, _) =>
        {
            _isClosed = true;
            _themeService.ThemeChanged -= _themeChangedHandler;
            _viewModel.Dispose();
        };
    }

    public bool MinimizeToTrayOnClose => _viewModel.MinimizeToTrayEnabled;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        _viewModel.SetWindowActive(true);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void UpdateMaximizedMargin()
    {
        if (WindowState == WindowState.Maximized)
        {
            var border = SystemParameters.WindowResizeBorderThickness;
            RootLayoutGrid.Margin = new Thickness(
                Math.Max(7, border.Left),
                Math.Max(7, border.Top),
                Math.Max(7, border.Right),
                Math.Max(7, border.Bottom));
        }
        else
        {
            RootLayoutGrid.Margin = new Thickness(0);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
