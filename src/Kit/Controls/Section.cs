using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Kit.Controls;

/// <summary>
/// A group: its heading, an optional <see cref="Action"/> at the heading's
/// right end, and its content in a card. Kit.xaml holds the template.
/// </summary>
public sealed partial class Section : ContentControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header),
        typeof(string),
        typeof(Section),
        new PropertyMetadata(
            string.Empty,
            (section, args) => AutomationProperties.SetName(section, (string)args.NewValue)
        )
    );

    public static readonly DependencyProperty ActionProperty = DependencyProperty.Register(
        nameof(Action),
        typeof(object),
        typeof(Section),
        new PropertyMetadata(null)
    );

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public object? Action
    {
        get => GetValue(ActionProperty);
        set => SetValue(ActionProperty, value);
    }
}
