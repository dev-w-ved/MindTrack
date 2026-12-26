using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MindTrack.App.Controls;

public partial class StateFeedbackBar : UserControl
{
    public static readonly DependencyProperty IsLoadingProperty =
        DependencyProperty.Register(nameof(IsLoading), typeof(bool), typeof(StateFeedbackBar), new PropertyMetadata(false));

    public static readonly DependencyProperty HasErrorProperty =
        DependencyProperty.Register(nameof(HasError), typeof(bool), typeof(StateFeedbackBar), new PropertyMetadata(false));

    public static readonly DependencyProperty ErrorMessageProperty =
        DependencyProperty.Register(nameof(ErrorMessage), typeof(string), typeof(StateFeedbackBar), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty StatusMessageProperty =
        DependencyProperty.Register(nameof(StatusMessage), typeof(string), typeof(StateFeedbackBar), new PropertyMetadata(null));

    public static readonly DependencyProperty LoadingLabelProperty =
        DependencyProperty.Register(nameof(LoadingLabel), typeof(string), typeof(StateFeedbackBar), new PropertyMetadata("Loading content"));

    public static readonly DependencyProperty RetryCommandProperty =
        DependencyProperty.Register(nameof(RetryCommand), typeof(ICommand), typeof(StateFeedbackBar), new PropertyMetadata(null));

    public StateFeedbackBar()
    {
        InitializeComponent();
    }

    public bool IsLoading
    {
        get => (bool)GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public bool HasError
    {
        get => (bool)GetValue(HasErrorProperty);
        set => SetValue(HasErrorProperty, value);
    }

    public string ErrorMessage
    {
        get => (string)GetValue(ErrorMessageProperty);
        set => SetValue(ErrorMessageProperty, value);
    }

    public string? StatusMessage
    {
        get => (string?)GetValue(StatusMessageProperty);
        set => SetValue(StatusMessageProperty, value);
    }

    public string LoadingLabel
    {
        get => (string)GetValue(LoadingLabelProperty);
        set => SetValue(LoadingLabelProperty, value);
    }

    public ICommand? RetryCommand
    {
        get => (ICommand?)GetValue(RetryCommandProperty);
        set => SetValue(RetryCommandProperty, value);
    }
}
