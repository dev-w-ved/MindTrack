using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class WebsitesView : UserControl
{
    private bool? _isCompactSummary;

    public WebsitesView()
    {
        InitializeComponent();
        SizeChanged += OnWebsitesSizeChanged;
    }

    private void OnWebsitesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 800;
        if (_isCompactSummary == compact)
            return;

        _isCompactSummary = compact;
        if (compact)
        {
            SummaryGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            SummaryGrid.ColumnDefinitions[1].Width = new GridLength(12);
            SummaryGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            SummaryGrid.ColumnDefinitions[3].Width = new GridLength(0);
            SummaryGrid.ColumnDefinitions[4].Width = new GridLength(0);
            SummaryGrid.ColumnDefinitions[5].Width = new GridLength(0);
            SummaryGrid.ColumnDefinitions[6].Width = new GridLength(0);
            SummarySpacerRow.Height = new GridLength(12);

            Grid.SetColumn(StatCard2, 2); Grid.SetRow(StatCard2, 0);
            Grid.SetColumn(StatCard3, 0); Grid.SetRow(StatCard3, 2);
            Grid.SetColumn(StatCard4, 2); Grid.SetRow(StatCard4, 2);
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

            Grid.SetColumn(StatCard2, 2); Grid.SetRow(StatCard2, 0);
            Grid.SetColumn(StatCard3, 4); Grid.SetRow(StatCard3, 0);
            Grid.SetColumn(StatCard4, 6); Grid.SetRow(StatCard4, 0);
        }
    }
}
