using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class ScreenTimeView : UserControl
{
    private bool? _isCompactSummary;
    private bool? _isCompactCharts;

    public ScreenTimeView()
    {
        InitializeComponent();
        SizeChanged += OnScreenTimeSizeChanged;
    }

    private void OnScreenTimeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var compactSummary = w < 840;
        if (_isCompactSummary != compactSummary)
        {
            _isCompactSummary = compactSummary;
            if (compactSummary)
            {
                SummaryGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                SummaryGrid.ColumnDefinitions[1].Width = new GridLength(12);
                SummaryGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                SummaryGrid.ColumnDefinitions[3].Width = new GridLength(0);
                SummaryGrid.ColumnDefinitions[4].Width = new GridLength(0);
                SummaryGrid.ColumnDefinitions[5].Width = new GridLength(0);
                SummaryGrid.ColumnDefinitions[6].Width = new GridLength(0);
                SummarySpacerRow.Height = new GridLength(12);

                Grid.SetColumn(KpiCard2, 2); Grid.SetRow(KpiCard2, 0);
                Grid.SetColumn(KpiCard3, 0); Grid.SetRow(KpiCard3, 2);
                Grid.SetColumn(KpiCard4, 2); Grid.SetRow(KpiCard4, 2);
            }
            else
            {
                SummaryGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                SummaryGrid.ColumnDefinitions[1].Width = new GridLength(12);
                SummaryGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                SummaryGrid.ColumnDefinitions[3].Width = new GridLength(12);
                SummaryGrid.ColumnDefinitions[4].Width = new GridLength(1, GridUnitType.Star);
                SummaryGrid.ColumnDefinitions[5].Width = new GridLength(12);
                SummaryGrid.ColumnDefinitions[6].Width = new GridLength(1, GridUnitType.Star);
                SummarySpacerRow.Height = new GridLength(0);

                Grid.SetColumn(KpiCard2, 2); Grid.SetRow(KpiCard2, 0);
                Grid.SetColumn(KpiCard3, 4); Grid.SetRow(KpiCard3, 0);
                Grid.SetColumn(KpiCard4, 6); Grid.SetRow(KpiCard4, 0);
            }
        }

        var compactCharts = w < 780;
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
