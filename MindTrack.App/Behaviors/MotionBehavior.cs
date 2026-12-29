using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MindTrack.App.Behaviors;

/// <summary>
/// Lightweight restrained motion helper (140-180ms transitions, zero idle CPU overhead)
/// that respects Windows reduced-motion settings automatically.
/// </summary>
public static class MotionBehavior
{
    public static readonly DependencyProperty AnimateOnContentChangeProperty =
        DependencyProperty.RegisterAttached(
            "AnimateOnContentChange",
            typeof(bool),
            typeof(MotionBehavior),
            new PropertyMetadata(false, OnAnimateOnContentChangeChanged));

    public static bool GetAnimateOnContentChange(DependencyObject obj) =>
        (bool)obj.GetValue(AnimateOnContentChangeProperty);

    public static void SetAnimateOnContentChange(DependencyObject obj, bool value) =>
        obj.SetValue(AnimateOnContentChangeProperty, value);

    private static void OnAnimateOnContentChangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ContentControl host)
            return;

        if ((bool)e.NewValue)
        {
            host.TargetUpdated += OnHostContentUpdated;
        }
        else
        {
            host.TargetUpdated -= OnHostContentUpdated;
        }
    }

    private static void OnHostContentUpdated(object? sender, System.Windows.Data.DataTransferEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        if (!SystemParameters.ClientAreaAnimation)
            return;

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(140);

        if (element.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            element.RenderTransform = translate;
        }

        var opacityAnim = new DoubleAnimation(0.86, 1.0, duration) { EasingFunction = easing };
        var slideAnim = new DoubleAnimation(4.0, 0.0, duration) { EasingFunction = easing };

        element.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }
}
