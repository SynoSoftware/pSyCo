using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.ViewModels;
using Windows.UI.ViewManagement;

namespace Syno.SyCo.Views;

/// <summary>The drive cards in one row from the left. All have one width, which goes down with the room. When they do not all fit,
/// the last place says how many more there are, and its tooltip which. The row is one Tab stop with the arrow keys inside.</summary>
public sealed partial class DriveStrip : UserControl
{
    // Shared by every instance, because Windows has one text size.
    private static readonly UISettings Display = new();
    // The widths at 100% Windows text size. A wider card would pull a name and its numbers apart, and a narrower one cuts a speed.
    private const double MostWidth = 212;
    private const double LeastWidth = 152;
    private const double Gap = 12;
    private readonly StackPanel _row = new()
    {
        Orientation = Orientation.Horizontal, Spacing = Gap, TabFocusNavigation = KeyboardNavigationMode.Once,
        XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled
    };
    private readonly TextBlock _moreText = new() { Style = (Style)Application.Current.Resources["SecondaryTextStyle"] };
    private readonly ContentControl _more;
    private DriveCards? _cards;
    private bool _isLow;

    public DriveStrip()
    {
        IsTabStop = false;
        _more = new() { Content = _moreText, IsTabStop = true, UseSystemFocusVisuals = true, VerticalContentAlignment = VerticalAlignment.Center };
        Content = _row;
        SizeChanged += (_, change) =>
        {
            if (change.NewSize.Width != change.PreviousSize.Width)
                Fit();
        };
        Loaded += (_, _) =>
        {
            Display.TextScaleFactorChanged += OnTextScale;
            Fit();
        };
        Unloaded += (_, _) => Display.TextScaleFactorChanged -= OnTextScale;
    }

    /// <summary>The cards to show. Set it once.</summary>
    internal DriveCards? Cards
    {
        get => _cards;
        set
        {
            _cards = value;
            value!.PropertyChanged += (_, _) => Fit();
            Fit();
        }
    }

    internal bool IsLow
    {
        get => _isLow;
        set
        {
            _isLow = value;
            foreach (var view in _row.Children.OfType<DriveCardView>())
                view.IsLow = value;
        }
    }

    internal void ApplyText()
    {
        AutomationProperties.SetName(_row, Strings.Get("drive_cards", "name"));
        Fit();
    }

    // UISettings raises its events off the UI thread.
    private void OnTextScale(UISettings sender, object args) => DispatcherQueue.TryEnqueue(Fit);

    private void Fit()
    {
        var cards = _cards?.Cards ?? [];
        if (cards.IsEmpty)
        {
            _row.Children.Clear();
            return;
        }
        if (ActualWidth == 0)
            return;
        var scale = Display.TextScaleFactor;
        var places = Math.Max(1, (int)((ActualWidth + Gap) / (LeastWidth * scale + Gap)));
        var shown = cards.Length <= places ? cards.Length : places - 1;
        var count = shown == cards.Length ? shown : shown + 1;
        var width = Math.Min(MostWidth * scale, Math.Floor((ActualWidth - Gap * (count - 1)) / count));

        var views = _row.Children.OfType<DriveCardView>().ToDictionary(static view => view.Card);
        List<FrameworkElement> wanted = [.. cards.Take(shown).Select(card => views.GetValueOrDefault(card) ?? new DriveCardView(card) { IsLow = _isLow })];
        if (shown < cards.Length)
        {
            _moreText.Text = Strings.Format("drive_cards", "more", cards.Length - shown);
            var names = string.Join('\n', cards.Skip(shown).Select(static card => card.Name));
            ToolTipService.SetToolTip(_more, names);
            AutomationProperties.SetName(_more, $"{_moreText.Text}, {names.Replace("\n", ", ", StringComparison.Ordinal)}");
            wanted.Add(_more);
        }
        // A view that stays is moved and never taken out, so it keeps the focus.
        foreach (var gone in _row.Children.Except(wanted).ToArray())
            _row.Children.Remove(gone);
        for (var place = 0; place < wanted.Count; place++)
        {
            if (wanted[place] is DriveCardView view)
                view.TextScale = scale;
            wanted[place].Width = width;
            var now = _row.Children.IndexOf(wanted[place]);
            if (now < 0)
                _row.Children.Insert(place, wanted[place]);
            else if (now != place)
                _row.Children.Move((uint)now, (uint)place);
        }
    }
}
