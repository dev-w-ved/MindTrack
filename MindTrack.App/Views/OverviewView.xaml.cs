using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class OverviewView : UserControl
{
    private bool? _isCompactTop;
    private bool? _isCompactSplit;

    public OverviewView()
    {
        InitializeComponent();
        SizeChanged += OnOverviewSizeChanged;
    }

    private void OnOverviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;

        var compactTop = w < 940;
        if (_isCompactTop != compactTop)
        {
            _isCompactTop = compactTop;
            if (compactTop)
            {
                BentoTopGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                TopSpacer1.Width = new GridLength(0);
                BentoTopGrid.ColumnDefinitions[2].Width = new GridLength(0);
                TopSpacer2.Width = new GridLength(0);
                BentoTopGrid.ColumnDefinitions[4].Width = new GridLength(0);
                TopSpacerRow1.Height = new GridLength(12);
                TopSpacerRow2.Height = new GridLength(12);

                Grid.SetColumn(ActiveUsageCard, 0);
                Grid.SetRow(ActiveUsageCard, 2);
                Grid.SetColumn(FocusSummaryCard, 0);
                Grid.SetRow(FocusSummaryCard, 4);
            }
            else
            {
                BentoTopGrid.ColumnDefinitions[0].Width = new GridLength(1.25, GridUnitType.Star);
                TopSpacer1.Width = new GridLength(14);
                BentoTopGrid.ColumnDefinitions[2].Width = new GridLength(1.1, GridUnitType.Star);
                TopSpacer2.Width = new GridLength(14);
                BentoTopGrid.ColumnDefinitions[4].Width = new GridLength(0.95, GridUnitType.Star);
                TopSpacerRow1.Height = new GridLength(0);
                TopSpacerRow2.Height = new GridLength(0);

                Grid.SetColumn(ActiveUsageCard, 2);
                Grid.SetRow(ActiveUsageCard, 0);
                Grid.SetColumn(FocusSummaryCard, 4);
                Grid.SetRow(FocusSummaryCard, 0);
            }
        }

        var compactSplit = w < 760;
        if (_isCompactSplit != compactSplit)
        {
            _isCompactSplit = compactSplit;
            ApplyResponsiveLayout(BentoMiddleGrid, AppUsageCard, MiddleSpacerCol, MiddleSpacerRow, compactSplit, 1.25);
            ApplyResponsiveLayout(BentoBottomGrid, InsightsQuickCard, BottomSpacerCol, BottomSpacerRow, compactSplit, 1.25);
        }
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
            spacerCol.Width = new GridLength(12);
            grid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            spacerRow.Height = new GridLength(0);
            Grid.SetColumn(rightCard, 2);
            Grid.SetRow(rightCard, 0);
        }
    }
}
