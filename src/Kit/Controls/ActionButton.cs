using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Kit.Controls;

/// <summary>
/// A labelled button: the icon <see cref="Glyph"/> before the one-word
/// <see cref="Text"/>, with a chevron after it while a flyout is attached.
/// Every labelled button is one, the shared dialog's included. Its tooltip
/// carries what the word does not say.
/// </summary>
public sealed partial class ActionButton : Button
{
    public static readonly DependencyProperty GlyphProperty = Register(nameof(Glyph));
    public static readonly DependencyProperty TextProperty = Register(nameof(Text));

    public static readonly DependencyProperty DestructiveProperty = DependencyProperty.Register(
        nameof(Destructive),
        typeof(bool),
        typeof(ActionButton),
        new PropertyMetadata(false, (button, _) => ((ActionButton)button).Warn())
    );

    public static readonly DependencyProperty IconOnlyProperty = DependencyProperty.Register(
        nameof(IconOnly),
        typeof(bool),
        typeof(ActionButton),
        new PropertyMetadata(false, (button, _) => ((ActionButton)button).ShowIconOnly())
    );

    // Kit.xaml sets this from a theme brush, so the warning colour follows the
    // window's theme. A page never sets it.
    public static readonly DependencyProperty CriticalBrushProperty = DependencyProperty.Register(
        nameof(CriticalBrush),
        typeof(Brush),
        typeof(ActionButton),
        new PropertyMetadata(null)
    );

    private bool _pointerOver;
    private bool _keyboardFocus;

    // The style the button had before it became icon-only, or UnsetValue for
    // the implicit one, so it comes back when the words fit again.
    private object _labelledStyle = DependencyProperty.UnsetValue;

    private readonly FontIcon _icon = new()
    {
        FontSize = (double)Application.Current.Resources["InlineIconSize"],
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _text = new()
    {
        TextWrapping = TextWrapping.NoWrap,
        TextLineBounds = TextLineBounds.Tight,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // Marks a button that opens a menu, as DropDownButton's chevron does.
    private readonly FontIcon _chevron = new()
    {
        FontSize = (double)Application.Current.Resources["ChevronIconSize"],
        Glyph = "\uE70D",
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Text
    {
        get => (string?)GetValue(TextProperty) ?? string.Empty;
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// The button destroys or discards something. It is neutral at rest, and
    /// its icon and word take the critical colour while the pointer is over it
    /// or it has keyboard focus (references/buttons.md, "Colour").
    /// </summary>
    public bool Destructive
    {
        get => (bool)GetValue(DestructiveProperty);
        set => SetValue(DestructiveProperty, value);
    }

    /// <summary>
    /// Shows the icon alone, with no fill until pointed at, as every icon-only
    /// button is. <see cref="ButtonRow"/> sets it while its row is too narrow
    /// for the words. The word stays the accessible name, and the tooltip
    /// stays as it is.
    /// </summary>
    public bool IconOnly
    {
        get => (bool)GetValue(IconOnlyProperty);
        set => SetValue(IconOnlyProperty, value);
    }

    public Brush? CriticalBrush
    {
        get => (Brush?)GetValue(CriticalBrushProperty);
        set => SetValue(CriticalBrushProperty, value);
    }

    public ActionButton()
    {
        AutomationProperties.SetAccessibilityView(_icon, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(_chevron, AccessibilityView.Raw);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _icon, _text, _chevron },
        };
        PointerEntered += (_, _) =>
        {
            _pointerOver = true;
            Warn();
        };
        PointerExited += (_, _) =>
        {
            _pointerOver = false;
            Warn();
        };
        GotFocus += (_, _) =>
        {
            _keyboardFocus = FocusState == FocusState.Keyboard;
            Warn();
        };
        LostFocus += (_, _) =>
        {
            _keyboardFocus = false;
            Warn();
        };
        IsEnabledChanged += (_, _) => Warn();
        RegisterPropertyChangedCallback(FlyoutProperty, (_, _) => ShowChevron());
    }

    // An icon-only button is 32 square, so it has no room for the chevron.
    private void ShowChevron() =>
        _chevron.Visibility = Flyout is null || IconOnly ? Visibility.Collapsed : Visibility.Visible;

    private void ShowIconOnly()
    {
        if (IconOnly)
        {
            _labelledStyle = ReadLocalValue(StyleProperty);
            Style = (Style)Application.Current.Resources["IconOnlyActionButtonStyle"];
        }
        else if (_labelledStyle == DependencyProperty.UnsetValue)
            ClearValue(StyleProperty);
        else
            SetValue(StyleProperty, _labelledStyle);
        _text.Visibility = IconOnly ? Visibility.Collapsed : Visibility.Visible;
        ShowChevron();
    }

    private static DependencyProperty Register(string name) =>
        DependencyProperty.Register(
            name,
            typeof(string),
            typeof(ActionButton),
            new PropertyMetadata(string.Empty, (button, _) => ((ActionButton)button).Update())
        );

    private void Warn()
    {
        if (Destructive && IsEnabled && (_pointerOver || _keyboardFocus) && CriticalBrush is { } brush)
        {
            _icon.Foreground = brush;
            _text.Foreground = brush;
            return;
        }
        _icon.ClearValue(IconElement.ForegroundProperty);
        _text.ClearValue(TextBlock.ForegroundProperty);
    }

    // A button whose content is not a string has no accessible name of its
    // own, so the word names it unless the caller has given a fuller name.
    private void Update()
    {
        var name = AutomationProperties.GetName(this);
        if (name.Length == 0 || name == _text.Text)
            AutomationProperties.SetName(this, Text);
        _icon.Glyph = Glyph;
        _text.Text = Text;
    }
}
