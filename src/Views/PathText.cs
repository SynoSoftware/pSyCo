using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Models;
using Windows.Foundation;
using Windows.UI.Text;

namespace Syno.SyCo.Views;

/// <summary>
/// One line that shows a path. Where the whole line does not fit, the path loses folders after its drive and keeps its
/// end (<see cref="ShortPath"/>), and a tooltip shows the whole line. A text without folders is cut off at its end.
/// </summary>
/// <remarks>
/// The whole line stays laid out while the short one shows, as in <see cref="DateCell"/>: a table sees that it is cut
/// off, and Narrator reads the whole path.
/// </remarks>
public sealed partial class PathText : Panel
{
    // Layout rounds a width by far less than this, so a text that just fits is not cut.
    private const double Tolerance = 0.01;

    private readonly TextBlock _full = Line();
    private readonly TextBlock _short = Line();
    private ToolTip? _tip;
    private string _path = string.Empty;
    private string? _sentence;
    // The room and the whole line's width that the short text was chosen for, so another layout pass measures no
    // candidate again.
    private (double Room, double FullWidth) _fitted = (double.NaN, double.NaN);
    private bool _isCut;
    private bool _isShort;

    public PathText()
    {
        AutomationProperties.SetAccessibilityView(_short, AccessibilityView.Raw);
        _short.Opacity = 0;
        Children.Add(_full);
        Children.Add(_short);
    }

    public string? Path
    {
        get => _path;
        set
        {
            if (_path == (value ?? string.Empty))
                return;
            _path = value ?? string.Empty;
            ShowWhole();
        }
    }

    /// <summary>The words to show, when <see cref="Path"/> is only a part of them; null for the path alone.</summary>
    public string? Sentence
    {
        get => _sentence;
        set
        {
            if (_sentence == value)
                return;
            _sentence = value;
            ShowWhole();
        }
    }

    /// <summary>The name Narrator reads in place of the line.</summary>
    public string Label
    {
        get => AutomationProperties.GetName(_full);
        set => AutomationProperties.SetName(_full, value);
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
        typeof(PathText),
        new PropertyMetadata(null, (element, args) =>
        {
            var owner = (PathText)element;
            owner._full.Style = (Style)args.NewValue;
            owner._short.Style = (Style)args.NewValue;
        })
    );

    /// <summary>The style of the line, so it matches the text beside it.</summary>
    public Style? TextStyle
    {
        get => (Style?)GetValue(TextStyleProperty);
        set => SetValue(TextStyleProperty, value);
    }

    private static TextBlock Line() => new()
    {
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };

    private void ShowWhole()
    {
        _full.Text = _sentence ?? _path;
        _fitted = (double.NaN, double.NaN);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var natural = new Size(double.PositiveInfinity, availableSize.Height);
        _full.Measure(natural);
        var fullWidth = _full.DesiredSize.Width;
        // A table's fit measures without a width limit, so a column fits the whole path.
        var isCut = fullWidth > availableSize.Width + Tolerance;
        if (isCut && _fitted != (availableSize.Width, fullWidth))
        {
            _short.Text = Shorten(availableSize.Width, natural);
            _fitted = (availableSize.Width, fullWidth);
        }
        var isShort = isCut && _short.Text.Length > 0;
        var shown = isShort ? _short : _full;
        if (isCut)
            shown.Measure(availableSize);
        Show(isCut, isShort);
        return shown.DesiredSize;
    }

    private string Shorten(double room, Size natural)
    {
        var at = _sentence is null ? 0 : _sentence.IndexOf(_path, StringComparison.Ordinal);
        if (at < 0)
            return string.Empty;
        return ShortPath.Fit(_path, Fits) is { } path ? InSentence(path) : string.Empty;

        bool Fits(string path)
        {
            _short.Text = InSentence(path);
            _short.Measure(natural);
            return _short.DesiredSize.Width <= room + Tolerance;
        }

        string InSentence(string path) =>
            _sentence is null ? path : string.Concat(_sentence.AsSpan(0, at), path, _sentence.AsSpan(at + _path.Length));
    }

    private void Show(bool isCut, bool isShort)
    {
        if (isShort != _isShort)
        {
            _isShort = isShort;
            _full.Opacity = isShort ? 0 : 1;
            _short.Opacity = isShort ? 1 : 0;
        }
        if (isCut == _isCut)
            return;
        _isCut = isCut;
        if (_tip is null)
        {
            var tip = new ToolTip();
            tip.Loading += (_, _) => tip.Content = _full.Text;
            _tip = tip;
        }
        ToolTipService.SetToolTip(this, isCut ? _tip : null);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bounds = new Rect(new Point(), finalSize);
        _full.Arrange(bounds);
        _short.Arrange(bounds);
        return finalSize;
    }
}
