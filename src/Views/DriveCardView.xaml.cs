using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>One drive's card: its picture, its name and an arrow for what the operations do there, then its speed and its IOPS, each
/// with the part of the most that the drive ever did. A click or Enter opens the <see cref="FilesAtOnceMenu"/> below it.</summary>
public sealed partial class DriveCardView : UserControl
{
    // A narrower card has room for the numbers or for the picture, and the name already says what the drive is.
    private const double LeastWidthWithBadge = 203;
    // A narrower card has no room for the words after a share.
    private const double LeastWidthWithPeakWords = 180;
    // One tooltip that stays while its words change, so it is readable while the drive works.
    private readonly ToolTip _tip = new();
    private double _textScale = 1;
    private bool _isLow;
    private bool _showsPeakWords = true;
    // The catalogue's words around a share, "{0} of peak", and their parts before and after the number: a language may
    // put the words first. The parts are read again only when the catalogue's text is another one.
    private string _peakWords = string.Empty;
    private string _beforeShare = string.Empty;
    private string _afterShare = string.Empty;

    internal DriveCardView(DriveCard card)
    {
        Card = card;
        InitializeComponent();
        ToolTipService.SetToolTip(this, _tip);
        FitRows();
        // The strip shows a view as long as the page has its card, so the two live as long as each other.
        card.PropertyChanged += (_, _) => Show();
        SizeChanged += (_, _) =>
        {
            ShowBadge();
            if (_showsPeakWords != HasRoomForPeakWords)
                Show();
        };
        Tapped += (_, args) =>
        {
            args.Handled = true;
            Focus(FocusState.Pointer);
            FilesAtOnceMenu.ShowBelow(this, card);
        };
        // A right click, the Menu key and Shift+F10.
        ContextRequested += (_, args) =>
        {
            args.Handled = true;
            FilesAtOnceMenu.ShowBelow(this, card);
        };
        KeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Enter or VirtualKey.Space) || args.KeyStatus.WasKeyDown)
                return;
            args.Handled = true;
            FilesAtOnceMenu.ShowBelow(this, card);
        };
        Show();
    }

    internal DriveCard Card { get; }

    /// <summary>The page is low, so the card shows only the line with the higher share.</summary>
    internal bool IsLow
    {
        get => _isLow;
        set
        {
            if (_isLow == value)
                return;
            _isLow = value;
            FitRows();
            Show();
        }
    }

    /// <summary>The Windows text size, 1 for 100%.</summary>
    internal double TextScale
    {
        get => _textScale;
        set
        {
            if (_textScale == value)
                return;
            _textScale = value;
            FitRows();
            ShowBadge();
            Show();
        }
    }

    // Before the first layout the card has no width yet, and the words show.
    private bool HasRoomForPeakWords => ActualWidth == 0 || ActualWidth >= LeastWidthWithPeakWords * _textScale;

    private void FitRows()
    {
        TitleRow.Height = new GridLength(24 * _textScale);
        FirstRow.Height = new GridLength(20 * _textScale);
        SecondRow.Height = new GridLength(_isLow ? 0 : 20 * _textScale);
    }

    private void ShowBadge() =>
        Badge.Visibility = Card.Face.Glyph.Length != 0 && ActualWidth >= LeastWidthWithBadge * _textScale ? Visibility.Visible : Visibility.Collapsed;

    private void Show()
    {
        var face = Card.Face;
        Badge.Glyph = face.Glyph;
        ShowBadge();
        Title.Text = face.Title;
        Letters.Text = face.Letters.Length == 0 ? string.Empty : "  " + face.Letters;
        Arrow.Glyph = face.Arrow;
        Arrow.Tone = face.Tone;
        Word.Text = face.Word;
        var limit = (Style)Resources[face.Tone switch { Tone.Success => "FullStyle", Tone.Critical => "OverloadedStyle", _ => "LimitStyle" }];
        var share = (Style)Resources["ShareStyle"];
        _showsPeakWords = HasRoomForPeakWords;
        var words = Strings.Get("drive_cards", "share_of_peak");
        if (!ReferenceEquals(words, _peakWords))
        {
            _peakWords = words;
            var number = words.IndexOf("{0}", StringComparison.Ordinal);
            (_beforeShare, _afterShare) = number < 0 ? (string.Empty, string.Empty) : (words[..number], words[(number + 3)..]);
        }
        var first = _isLow ? face.IsLimitedByRequests ? face.Requests : face.Speed : face.Speed;
        var firstStyle = _isLow || !face.IsLimitedByRequests ? limit : share;
        Show(first, firstStyle, FirstNumber, FirstUnit, FirstShare, FirstShareBefore, FirstShareValue, FirstShareAfter);
        Show(_isLow ? null : face.Requests, !_isLow && face.IsLimitedByRequests ? limit : share,
            SecondNumber, SecondUnit, SecondShare, SecondShareBefore, SecondShareValue, SecondShareAfter);
        if (_tip.Content as string == face.ToolTip)
            return;
        _tip.Content = face.ToolTip;
        AutomationProperties.SetName(this, face.ToolTip.Replace("\n", ", ", StringComparison.Ordinal));
    }

    private void Show(DriveLine? line, Style style, TextBlock number, TextBlock unit, TextBlock share,
        Microsoft.UI.Xaml.Documents.Run before, Microsoft.UI.Xaml.Documents.Run value, Microsoft.UI.Xaml.Documents.Run after)
    {
        number.Text = line?.Number ?? string.Empty;
        unit.Text = line?.Unit ?? string.Empty;
        var text = line?.Share ?? string.Empty;
        var hasWords = text.Length != 0 && _showsPeakWords;
        before.Text = hasWords ? _beforeShare : string.Empty;
        value.Text = text;
        after.Text = hasWords ? _afterShare : string.Empty;
        share.Style = style;
    }
}
