using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Kit.Controls;

/// <summary>
/// A small status glyph whose colour says what it means and whose
/// <see cref="Text"/> names it in a tooltip and to UI Automation. A status
/// colour always comes with a glyph that differs per status, so colour is never
/// the only signal. An empty <see cref="Glyph"/> shows nothing.
/// </summary>
public sealed partial class StatusIcon : Control
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph),
        typeof(string),
        typeof(StatusIcon),
        new PropertyMetadata(string.Empty, (icon, _) => ((StatusIcon)icon).Update())
    );

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone),
        typeof(Tone),
        typeof(StatusIcon),
        new PropertyMetadata(Tone.Neutral, (icon, _) => ((StatusIcon)icon).Update())
    );

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(StatusIcon),
        new PropertyMetadata(string.Empty, (icon, _) => ((StatusIcon)icon).Update())
    );

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public Tone Tone
    {
        get => (Tone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        Update();
    }

    private void Update()
    {
        Visibility = Glyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(this, Text.Length > 0 ? Text : null);
        AutomationProperties.SetName(this, Text);
        VisualStateManager.GoToState(this, Tone.ToString(), false);
    }
}
