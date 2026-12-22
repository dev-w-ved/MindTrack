namespace MindTrack.App.ViewModels;

public enum NavPage
{
    Overview,
    ScreenTime,
    Applications,
    Websites,
    Focus,
    Limits,
    Breaks,
    Insights,
    Settings
}

public sealed class NavItemViewModel : ObservableObject
{
    private bool _isSelected;

    public NavItemViewModel(NavPage page, string title, string iconKey)
    {
        Page = page;
        Title = title;
        IconKey = iconKey;
    }

    public NavPage Page { get; }
    public string Title { get; }
    public string IconKey { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
