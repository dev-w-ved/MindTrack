using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class OverviewView : UserControl
{
    private bool? _isCompact;

    public OverviewView()
    {
        InitializeComponent();
        SizeChanged += OnOverviewSizeChanged;
    }

    private void OnOverviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 740;
        if (_isCompact == compact)
            return;

        _isCompact = compact;
        ApplyResponsiveLayout(HeroGrid, HeroRightCard, HeroSpacerColumn, HeroSpacerRow, compact, 1.2);
        ApplyResponsiveLayout(FocusInsightsGrid, InsightsRightCard, FocusSpacerColumn, FocusSpacerRow, compact, 1.2);
    }

    private static void ApplyResponsiveLayout(
        Grid grid,
        FrameworkElement rightCard,
        ColumnDefinition spacerCol,
        RowDefinition spacerRow,
        bool compact,
        double leftWeight)
    {
        if (compact)
        {
            grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            spacerCol.Width = new GridLength(0);
            grid.ColumnDefinitions[2].Width = new GridLength(0);
            spacerRow.Height = new GridLength(16);
            Grid.SetColumn(rightCard, 0);
            Grid.SetRow(rightCard, 2);
        }
        else
        {
            grid.ColumnDefinitions[0].Width = new GridLength(leftWeight, GridUnitType.Star);
            spacerCol.Width = new GridLength(16);
            grid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            spacerRow.Height = new GridLength(0);
            Grid.SetColumn(rightCard, 2);
            Grid.SetRow(rightCard, 0);
        }
    }
}
