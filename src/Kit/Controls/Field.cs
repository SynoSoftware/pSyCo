using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Kit.Controls;

/// <summary>
/// A value led by its icon and label. The implicit style in Kit.xaml draws a
/// property row; <c>StatisticStyle</c> draws the same parts as a statistic.
/// </summary>
public sealed partial class Field : ContentControl
{
    public static readonly DependencyProperty GlyphProperty = Text(nameof(Glyph));
    public static readonly DependencyProperty LabelProperty = Text(nameof(Label));
    public static readonly DependencyProperty ActionProperty = DependencyProperty.Register(
        nameof(Action),
        typeof(object),
        typeof(Field),
        new PropertyMetadata(null)
    );

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>
    /// A button that follows the value and acts on it. A stretched
    /// HorizontalContentAlignment puts it at the field's right end instead.
    /// </summary>
    public object? Action
    {
        get => GetValue(ActionProperty);
        set => SetValue(ActionProperty, value);
    }

    private static DependencyProperty Text(string name) =>
        DependencyProperty.Register(name, typeof(string), typeof(Field), new PropertyMetadata(string.Empty));
}
