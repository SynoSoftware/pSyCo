using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Kit.Controls;

/// <summary>
/// What a page or list shows when it has nothing: <see cref="Title"/>, one line
/// of <see cref="Detail"/>, and the action that fills it as content.
/// </summary>
public sealed partial class EmptyState : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(EmptyState),
        new PropertyMetadata(string.Empty)
    );

    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail),
        typeof(string),
        typeof(EmptyState),
        new PropertyMetadata(string.Empty)
    );

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Detail
    {
        get => (string)GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }
}
