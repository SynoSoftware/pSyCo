using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Models;
using Windows.Foundation;
using Windows.UI.Text;

namespace Syno.SyCo.Views;

/// <summary>
/// A date column's cell: the row's full date when it fits the column, else <see cref="ListFormats.ShortDate(DateTimeOffset)"/>.
/// A column fits its cells by their full dates, so the short text never makes a column narrower.
/// </summary>
/// <remarks>
/// The full date stays laid out at the cell's width while the short text shows, as the table's own header label does:
/// the table sees it cut off and widens a column the person did not size, and Narrator reads the full date.
/// </remarks>
public sealed partial class DateCell : Panel
{
    // The loaded cells that show a short text, so the minute's refresh rewords only them. The window's thread alone
    // uses it.
    private static readonly HashSet<DateCell> Shortened = [];

    private readonly TextBlock _full = Line();
    private readonly TextBlock _short = Line();
    private DateTimeOffset? _date;
    private string _fullText = string.Empty;
    // The short text of the date; null until a narrow column needs it, and for a format with nothing shorter.
    private string? _shortText;
    private bool _isWorded;
    private string _shownShort = string.Empty;
    private bool _isShort;

    public DateCell()
    {
        AutomationProperties.SetAccessibilityView(_short, AccessibilityView.Raw);
        _short.Opacity = 0;
        Children.Add(_full);
        Children.Add(_short);
        Loaded += (sender, args) => Follow();
        Unloaded += (sender, args) =>
        {
            // WinUI can send Unloaded to a cell still in the tree.
            if (!IsLoaded)
                Shortened.Remove(this);
        };
    }

    /// <summary>The row's date, which the short text is made from.</summary>
    public DateTimeOffset? Date
    {
        get => _date;
        set
        {
            _date = value;
            Reset();
        }
    }

    /// <summary>The row's full date, in the list format.</summary>
    public string Text
    {
        get => _fullText;
        set
        {
            _fullText = value ?? string.Empty;
            _full.Text = _fullText;
            Reset();
        }
    }

    public TextDecorations TextDecorations
    {
        get => _full.TextDecorations;
        set
        {
            _full.TextDecorations = value;
            _short.TextDecorations = value;
        }
    }

    public static readonly DependencyProperty TextStyleProperty = DependencyProperty.Register(
        nameof(TextStyle),
        typeof(Style),
        typeof(DateCell),
        new PropertyMetadata(null, (cell, args) =>
        {
            var owner = (DateCell)cell;
            owner._full.Style = (Style)args.NewValue;
            owner._short.Style = (Style)args.NewValue;
        })
    );

    /// <summary>The style of both texts, so the cell matches the text cells beside it.</summary>
    public Style? TextStyle
    {
        get => (Style?)GetValue(TextStyleProperty);
        set => SetValue(TextStyleProperty, value);
    }

    /// <summary>Words the short texts on screen again; the window's minute timer calls it.</summary>
    internal static void Reword()
    {
        foreach (var cell in Shortened)
        {
            cell._shortText = cell._date is { } date ? ListFormats.ShortDate(date) : null;
            cell.ShowShort(cell._shortText ?? string.Empty);
        }
    }

    private static TextBlock Line() => new()
    {
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>The width of a full date in the list format. Digits are equally wide, so one long date stands for all.</summary>
    internal static double FullWidth()
    {
        var line = Line();
        line.Text = ListFormats.Date(new DateTimeOffset(new DateTime(2026, 12, 28, 10, 58, 0)));
        line.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return line.DesiredSize.Width;
    }

    // A new row or a new format: the short text is worded again when a narrow column needs it.
    private void Reset()
    {
        _isWorded = false;
        InvalidateMeasure();
    }

    private void ShowShort(string text)
    {
        if (text == _shownShort)
            return;
        _shownShort = text;
        _short.Text = text;
    }

    private void Follow()
    {
        if (_isShort && IsLoaded)
            Shortened.Add(this);
        else
            Shortened.Remove(this);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var natural = new Size(double.PositiveInfinity, availableSize.Height);
        _full.Measure(natural);
        var fullWidth = _full.DesiredSize.Width;
        // A fit measures without a width limit, so it takes the full date's width.
        var isShort = _fullText.Length > 0 && !ListFormats.FullDateFits(availableSize.Width, fullWidth);
        if (isShort && !_isWorded)
        {
            _shortText = _date is { } date ? ListFormats.ShortDate(date) : null;
            _isWorded = true;
        }
        // A format with nothing shorter shows the full date cut off.
        isShort &= _shortText is not null;
        ShowShort(isShort ? _shortText! : string.Empty);
        _short.Measure(natural);

        if (isShort != _isShort)
        {
            _isShort = isShort;
            _full.Opacity = isShort ? 0 : 1;
            _short.Opacity = isShort ? 1 : 0;
            Follow();
        }
        var width = isShort ? _short.DesiredSize.Width : fullWidth;
        return new Size(width, Math.Max(_full.DesiredSize.Height, _short.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bounds = new Rect(new Point(), finalSize);
        _full.Arrange(bounds);
        _short.Arrange(bounds);
        return finalSize;
    }
}
