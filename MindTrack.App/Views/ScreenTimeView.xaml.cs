using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class ScreenTimeView : UserControl
{
    private enum SummaryLayoutMode
    {
        FourColumn,
        TwoColumn,
        OneColumn
    }

    private SummaryLayoutMode? _summaryLayoutMode;
    private bool? _isCompactCharts;
    private bool? _isCompactHeader;
    private bool? _isWrappedToolbar;

    public ScreenTimeView()
    {
        InitializeComponent();
        SizeChanged += OnScreenTimeSizeChanged;
    }

    private void OnScreenTimeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;

        var compactHeader = w < 640;
        if (_isCompactHeader != compactHeader)
        {
            _isCompactHeader = compactHeader;
            if (compactHeader)
            {
                HeaderActionCol.Width = new GridLength(0);
                Grid.SetColumn(HeaderActionsPanel, 0);
                Grid.SetRow(HeaderActionsPanel, 1);
                HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
                HeaderActionsPanel.Margin = new Thickness(0, 12, 0, 0);
            }
            else
            {
                HeaderActionCol.Width = GridLength.Auto;
                Grid.SetColumn(HeaderActionsPanel, 1);
                Grid.SetRow(HeaderActionsPanel, 0);
                HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
                HeaderActionsPanel.Margin = new Thickness(0);
            }
        }

        var wrappedToolbar = w < 945;
        if (_isWrappedToolbar != wrappedToolbar)
        {
            _isWrappedToolbar = wrappedToolbar;
            ToolbarDivider.Visibility = wrappedToolbar ? Visibility.Collapsed : Visibility.Visible;
            CustomRangePanel.Margin = wrappedToolbar ? new Thickness(2, 8, 2, 2) : new Thickness(4, 2, 2, 2);
        }

        var targetMode = w switch
        {
            < 560 => SummaryLayoutMode.OneColumn,
            < 980 => SummaryLayoutMode.TwoColumn,
            _ => SummaryLayoutMode.FourColumn
        };

        if (_summaryLayoutMode != targetMode)
        {
            _summaryLayoutMode = targetMode;
            switch (targetMode)
            {
                case SummaryLayoutMode.OneColumn:
                    SummaryGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                    SummaryGrid.ColumnDefinitions[1].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[2].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[3].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[4].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[5].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[6].Width = new GridLength(0);
                    SummarySpacerRow.Height = new GridLength(12);
                    SummarySpacerRow2.Height = new GridLength(12);
                    SummarySpacerRow3.Height = new GridLength(12);

                    Grid.SetColumn(KpiCard2, 0); Grid.SetRow(KpiCard2, 2);
                    Grid.SetColumn(KpiCard3, 0); Grid.SetRow(KpiCard3, 4);
                    Grid.SetColumn(KpiCard4, 0); Grid.SetRow(KpiCard4, 6);
                    break;

                case SummaryLayoutMode.TwoColumn:
                    SummaryGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                    SummaryGrid.ColumnDefinitions[1].Width = new GridLength(12);
                    SummaryGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                    SummaryGrid.ColumnDefinitions[3].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[4].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[5].Width = new GridLength(0);
                    SummaryGrid.ColumnDefinitions[6].Width = new GridLength(0);
                    SummarySpacerRow.Height = new GridLength(12);
                    SummarySpacerRow2.Height = new GridLength(0);
                    SummarySpacerRow3.Height = new GridLength(0);

                    Grid.SetColumn(KpiCard2, 2); Grid.SetRow(KpiCard2, 0);
                    Grid.SetColumn(KpiCard3, 0); Grid.SetRow(KpiCard3, 2);
                    Grid.SetColumn(KpiCard4, 2); Grid.SetRow(KpiCard4, 2);
                    break;

                default:
                    SummaryGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                    SummaryGrid.ColumnDefinitions[1].Width = new GridLength(12);
                    SummaryGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                    SummaryGrid.ColumnDefinitions[3].Width = new GridLength(12);
                    SummaryGrid.ColumnDefinitions[4].Width = new GridLength(1, GridUnitType.Star);
                    SummaryGrid.ColumnDefinitions[5].Width = new GridLength(12);
                    SummaryGrid.ColumnDefinitions[6].Width = new GridLength(1, GridUnitType.Star);
                    SummarySpacerRow.Height = new GridLength(0);
                    SummarySpacerRow2.Height = new GridLength(0);
                    SummarySpacerRow3.Height = new GridLength(0);

                    Grid.SetColumn(KpiCard2, 2); Grid.SetRow(KpiCard2, 0);
                    Grid.SetColumn(KpiCard3, 4); Grid.SetRow(KpiCard3, 0);
                    Grid.SetColumn(KpiCard4, 6); Grid.SetRow(KpiCard4, 0);
                    break;
            }
        }

        var compactCharts = w < 880;
        if (_isCompactCharts != compactCharts)
        {
            _isCompactCharts = compactCharts;
            if (compactCharts)
            {
                ChartsGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                ChartsSpacerCol.Width = new GridLength(0);
                ChartsGrid.ColumnDefinitions[2].Width = new GridLength(0);
                ChartsSpacerRow.Height = new GridLength(16);
                Grid.SetColumn(CategoryChartCard, 0);
                Grid.SetRow(CategoryChartCard, 2);
            }
            else
            {
                ChartsGrid.ColumnDefinitions[0].Width = new GridLength(1.3, GridUnitType.Star);
                ChartsSpacerCol.Width = new GridLength(16);
                ChartsGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                ChartsSpacerRow.Height = new GridLength(0);
                Grid.SetColumn(CategoryChartCard, 2);
                Grid.SetRow(CategoryChartCard, 0);
            }
        }
    }
}
