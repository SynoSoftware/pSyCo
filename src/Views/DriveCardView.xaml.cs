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
    private bool _isLow;

    internal DriveCardView(DriveCard card)
    {
        Card = card;
        InitializeComponent();
        // The strip shows a view as long as the page has its card, so the two live as long as each other.
        card.PropertyChanged += (_, _) => Show();
        SizeChanged += (_, _) => ShowBadge();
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
            SecondRow.Height = new GridLength(value ? 0 : 20);
            Show();
        }
    }

    private void ShowBadge() =>
        Badge.Visibility = Card.Face.Glyph.Length != 0 && ActualWidth >= LeastWidthWithBadge ? Visibility.Visible : Visibility.Collapsed;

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
        if (_isLow)
        {
            Show(face.IsLimitedByRequests ? face.Requests : face.Speed, limit, FirstNumber, FirstUnit, FirstShare);
            Show(null, share, SecondNumber, SecondUnit, SecondShare);
        }
        else
        {
            Show(face.Speed, face.IsLimitedByRequests ? share : limit, FirstNumber, FirstUnit, FirstShare);
            Show(face.Requests, face.IsLimitedByRequests ? limit : share, SecondNumber, SecondUnit, SecondShare);
        }
        if (ToolTipService.GetToolTip(this) as string == face.ToolTip)
            return;
        ToolTipService.SetToolTip(this, face.ToolTip);
        AutomationProperties.SetName(this, face.ToolTip.Replace("\n", ", ", StringComparison.Ordinal));
    }

    private static void Show(DriveLine? line, Style style, TextBlock number, TextBlock unit, TextBlock share)
    {
        number.Text = line?.Number ?? string.Empty;
        unit.Text = line?.Unit ?? string.Empty;
        share.Text = line?.Share ?? string.Empty;
        share.Style = style;
    }
}
