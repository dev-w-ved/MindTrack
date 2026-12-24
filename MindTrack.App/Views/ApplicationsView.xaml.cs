using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class ApplicationsView : UserControl
{
    private bool? _isCompact;

    public ApplicationsView()
    {
        InitializeComponent();
        SizeChanged += OnApplicationsSizeChanged;
    }

    private void OnApplicationsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 780;
        if (_isCompact == compact)
            return;

        _isCompact = compact;
        if (compact)
        {
            SplitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            SplitSpacerCol.Width = new GridLength(0);
            SplitGrid.ColumnDefinitions[2].Width = new GridLength(0);
            SplitSpacerRow.Height = new GridLength(16);
            Grid.SetColumn(DetailCard, 0);
            Grid.SetRow(DetailCard, 2);
            AppsListCard.MaxHeight = 360;
        }
        else
        {
            SplitGrid.ColumnDefinitions[0].Width = new GridLength(1.45, GridUnitType.Star);
            SplitSpacerCol.Width = new GridLength(16);
            SplitGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            SplitSpacerRow.Height = new GridLength(0);
            Grid.SetColumn(DetailCard, 2);
            Grid.SetRow(DetailCard, 0);
            AppsListCard.MaxHeight = double.PositiveInfinity;
        }
    }
}
