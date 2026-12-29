using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MindTrack.Core.Models;

namespace MindTrack.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value is Visibility v && v == Visibility.Visible;
        return Invert ? !visible : visible;
    }
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is not null && (value is not string s || !string.IsNullOrWhiteSpace(s));
        if (Invert) hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class CategoryToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var cat = value is AppCategory c ? c : AppCategory.Neutral;
        var key = cat switch
        {
            AppCategory.Productive => "CatProductiveBrush",
            AppCategory.Entertainment => "CatEntertainmentBrush",
            AppCategory.Social => "CatSocialBrush",
            AppCategory.Communication => "CatCommunicationBrush",
            AppCategory.Education => "CatEducationBrush",
            AppCategory.Gaming => "CatGamingBrush",
            _ => "CatNeutralBrush"
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class TrackingStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var state = value is TrackingState s ? s : TrackingState.Stopped;
        var key = state switch
        {
            TrackingState.Active => "SecondaryAccentBrush",
            TrackingState.Idle => "WarningBrush",
            TrackingState.Paused => "DangerBrush",
            TrackingState.Recovering => "WarningBrush",
            TrackingState.Error => "DangerBrush",
            TrackingState.Unknown => "WarningBrush",
            TrackingState.Locked => "MutedTextBrush",
            TrackingState.Suspended => "MutedTextBrush",
            _ => "MutedTextBrush"
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class ResourceKeyConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string key && !string.IsNullOrWhiteSpace(key))
        {
            return Application.Current?.TryFindResource(key);
        }
        return null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class InsightAccentToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isBar = string.Equals(parameter as string, "Bar", StringComparison.OrdinalIgnoreCase);
        var kind = (value as string)?.Trim() ?? "Neutral";
        var key = kind switch
        {
            "Primary" => isBar ? "PrimaryAccentBrush" : "PrimaryAccentTextBrush",
            "Success" => isBar ? "SecondaryAccentBrush" : "SecondaryAccentTextBrush",
            "Warning" => isBar ? "WarningBrush" : "WarningTextBrush",
            "Danger" or "Error" => isBar ? "DangerBrush" : "DangerTextBrush",
            "Secondary" or "Info" => isBar ? "InfoAccentBrush" : "InfoAccentTextBrush",
            _ => isBar ? "SecondaryBorderBrush" : "SecondaryTextBrush"
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class FocusStatusToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var status = (value as string)?.Trim() ?? string.Empty;
        var key = status switch
        {
            "Completed" => "SecondaryAccentTextBrush",
            "Paused" => "WarningTextBrush",
            "Interrupted" or "Cancelled" => "DangerTextBrush",
            "Active" or "Running" => "PrimaryAccentTextBrush",
            _ => "SecondaryTextBrush"
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BreakActionToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var action = (value as string)?.Trim() ?? string.Empty;
        var key = action switch
        {
            "Completed" => "SecondaryAccentTextBrush",
            "Snoozed" => "WarningTextBrush",
            "Dismissed" => "InfoAccentTextBrush",
            _ => "SecondaryTextBrush"
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class LimitWarningToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isText = string.Equals(parameter as string, "Text", StringComparison.OrdinalIgnoreCase);
        var state = value is LimitWarningState w ? w : LimitWarningState.None;
        var key = state switch
        {
            LimitWarningState.Reached100 => isText ? "DangerTextBrush" : "DangerBrush",
            LimitWarningState.Warn90 or LimitWarningState.Warn75 => isText ? "WarningTextBrush" : "WarningBrush",
            _ => isText ? "SecondaryAccentTextBrush" : "SecondaryAccentBrush"
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
