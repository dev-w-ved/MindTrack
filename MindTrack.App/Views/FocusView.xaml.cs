using System.Windows;
using System.Windows.Controls;

namespace MindTrack.App.Views;

public partial class FocusView : UserControl
{
    private bool? _isCompact;

    public FocusView()
    {
        InitializeComponent();
        SizeChanged += OnFocusSizeChanged;
    }

    private void OnFocusSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 760;
        if (_isCompact == compact)
            return;

        _isCompact = compact;
        if (compact)
        {
            OptionsGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            OptionsSpacerCol.Width = new GridLength(0);
            OptionsGrid.ColumnDefinitions[2].Width = new GridLength(0);
            OptionsSpacerRow.Height = new GridLength(16);
            Grid.SetColumn(BlocklistCard, 0);
            Grid.SetRow(BlocklistCard, 2);
        }
        else
        {
            OptionsGrid.ColumnDefinitions[0].Width = new GridLength(1.1, GridUnitType.Star);
            OptionsSpacerCol.Width = new GridLength(16);
            OptionsGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            OptionsSpacerRow.Height = new GridLength(0);
            Grid.SetColumn(BlocklistCard, 2);
            Grid.SetRow(BlocklistCard, 0);
        }
    }
}
