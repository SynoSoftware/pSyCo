using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Kit.Controls;

/// <summary>
/// A row of buttons that are one size: each is as wide as the widest, and they
/// stand 8 apart (the owner's button ruling, references/buttons.md). When the
/// row is narrower than its buttons with their words, every
/// <see cref="ActionButton"/> in it shows its icon alone, so the row never
/// wraps or clips. The row learns its width only from a parent that limits it,
/// such as a star column; an Auto column never does. The dialog's buttons
/// follow the same size rule through <see cref="WidestOf"/>. A button that is
/// off shows its tooltip too, which then says why it is off.
/// </summary>
public sealed partial class ButtonRow : Panel
{
    private const double Gap = 8;

    private bool _iconOnly;

    // The width the buttons need with their words, from the last measure that
    // showed them. While the row is icon-only it shows the words again once
    // this width is free, so a change of width switches at most once.
    private double _labelledWidth;

    public ButtonRow() => Loaded += (_, _) => AddCovers();

    // Windows gives the pointer over a button that is off to what lies behind
    // the button, so a cover there shows the button's tooltip.
    private void AddCovers()
    {
        if (Children.OfType<Cover>().Any())
            return;
        foreach (var button in Children.OfType<ActionButton>().ToArray())
            Children.Insert(0, new Cover(button));
    }

    /// <summary>
    /// Measures each element at its natural size and returns the widest width,
    /// or <paramref name="minimum"/> when that is wider.
    /// </summary>
    public static double WidestOf(IEnumerable<FrameworkElement> buttons, double minimum = 0)
    {
        var widest = minimum;
        foreach (var button in buttons)
        {
            button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, button.DesiredSize.Width);
        }
        return widest;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Shown();
        // A button left-aligned in its slot would keep its own width.
        foreach (var button in shown.Where(button => button.HorizontalAlignment != HorizontalAlignment.Stretch))
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (shown.Count == 0)
            return new Size(0, 0);
        if (_iconOnly && availableSize.Width >= _labelledWidth)
            _iconOnly = false;
        ShowIconOnly(shown);
        var width = RowWidth(shown);
        if (!_iconOnly)
        {
            _labelledWidth = width;
            if (width > availableSize.Width)
            {
                _iconOnly = true;
                ShowIconOnly(shown);
                width = RowWidth(shown);
            }
        }
        return new Size(width, shown.Max(button => button.DesiredSize.Height));
    }

    private static double RowWidth(List<FrameworkElement> shown) =>
        WidestOf(shown) * shown.Count + Gap * (shown.Count - 1);

    // Setting the same value again changes nothing, so a button added to the
    // row takes the row's form without re-measuring the others.
    private void ShowIconOnly(List<FrameworkElement> shown)
    {
        foreach (var button in shown.OfType<ActionButton>())
            button.IconOnly = _iconOnly;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown();
        if (shown.Count == 0)
            return finalSize;
        var widest = shown.Max(button => button.DesiredSize.Width);
        var left = 0.0;
        foreach (var button in shown)
        {
            button.Arrange(new Rect(left, 0, widest, finalSize.Height));
            left += widest + Gap;
        }
        foreach (var cover in Children.OfType<Cover>())
        {
            var place = shown.IndexOf(cover.Button);
            cover.Arrange(place < 0 ? new Rect(0, 0, 0, 0) : new Rect(place * (widest + Gap), 0, widest, finalSize.Height));
        }
        return finalSize;
    }

    private List<FrameworkElement> Shown() =>
        Children.OfType<FrameworkElement>().Where(button => button is not Cover && button.Visibility == Visibility.Visible).ToList();

    private sealed partial class Cover : Grid
    {
        internal Cover(ActionButton button)
        {
            Button = button;
            Background = new SolidColorBrush(Colors.Transparent);
            button.RegisterPropertyChangedCallback(ToolTipService.ToolTipProperty, (_, _) => Take());
            Take();
        }

        internal ActionButton Button { get; }

        // One tooltip object can't have two owners; a text can.
        private void Take() => ToolTipService.SetToolTip(this, ToolTipService.GetToolTip(Button) as string);
    }
}
