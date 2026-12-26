using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MindTrack.App.Controls;

public partial class KpiStatCard : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(KpiStatCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(string), typeof(KpiStatCard), new PropertyMetadata("0m"));

    public static readonly DependencyProperty SubtitleProperty =
        DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(KpiStatCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty AccentBrushProperty =
        DependencyProperty.Register(nameof(AccentBrush), typeof(Brush), typeof(KpiStatCard), new PropertyMetadata(null));

    public static readonly DependencyProperty ValueBrushProperty =
        DependencyProperty.Register(nameof(ValueBrush), typeof(Brush), typeof(KpiStatCard), new PropertyMetadata(null));

    public static readonly DependencyProperty CardBackgroundProperty =
        DependencyProperty.Register(nameof(CardBackground), typeof(Brush), typeof(KpiStatCard), new PropertyMetadata(null));

    public KpiStatCard()
    {
        InitializeComponent();
        SetResourceReference(AccentBrushProperty, "PrimaryAccentBrush");
        SetResourceReference(ValueBrushProperty, "PrimaryTextBrush");
        SetResourceReference(CardBackgroundProperty, "CardBackgroundBrush");
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush ValueBrush
    {
        get => (Brush)GetValue(ValueBrushProperty);
        set => SetValue(ValueBrushProperty, value);
    }

    public Brush CardBackground
    {
        get => (Brush)GetValue(CardBackgroundProperty);
        set => SetValue(CardBackgroundProperty, value);
    }
}
