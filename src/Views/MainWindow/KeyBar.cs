using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Commands;
using Windows.Foundation;

namespace Syno.SyCo.Views;

// The window's last row: the key bar at the left and the status bar at the right.
public sealed partial class MainWindow
{
    // The least room in which a message with its progress can be read.
    private const double MessageWidth = 320;

    private bool _keysShowWords = true;

    // Measured when a text changes, so a change of the window's size only compares them.
    private double _keyBarWidth;
    private double _wordlessKeyBarWidth;

    private void SetPageKey(CommandId id)
    {
        PageKey.Command = CommandFor(id);
        MeasureKeyBar();
    }

    private void MeasureKeyBar()
    {
        KeyBar.Visibility = Visibility.Visible;
        _wordlessKeyBarWidth = WidthWith(words: false);
        _keyBarWidth = WidthWith(words: true);
        FitKeyBar();

        double WidthWith(bool words)
        {
            ShowKeyWords(words);
            KeyBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return KeyBar.DesiredSize.Width;
        }
    }

    /// <summary>
    /// Gives the row's width to what the person needs: first the keys lose their words, then the status bar's buttons do, and
    /// in the narrowest window a message takes the keys' place until it closes. The row keeps its height, so the page above it
    /// never moves.
    /// </summary>
    private void FitKeyBar()
    {
        // The setting hides the keys on the Commander page only; the other pages keep their page key.
        var isOn = _preferences.Current.ShowKeyBar || _model.Page != PageId.Commander;
        var room = Root.ActualWidth > 0 ? Root.ActualWidth - BottomRow.Padding.Left - BottomRow.Padding.Right : double.PositiveInfinity;
        var message = _status.HasMessage ? MessageWidth : 0;
        var words = _keyBarWidth + message + _status.ButtonsWidth <= room;
        var fits = _wordlessKeyBarWidth + message + _status.ButtonsWidth <= room;
        var yields = message > 0 && _wordlessKeyBarWidth + message + _status.WordlessButtonsWidth > room;

        if (_keysShowWords != words)
            ShowKeyWords(words);
        var showsKeys = isOn && !yields;
        _status.ShowsWords = showsKeys ? fits : message + _status.ButtonsWidth <= room;
        KeyBar.Visibility = showsKeys ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowKeyWords(bool shown)
    {
        _keysShowWords = shown;
        foreach (var key in _commanderKeys)
            UpdateKey(key);
        UpdateKey(PageKey);
    }

    private void UpdateKey(ActionButton button)
    {
        var command = (Command)button.Command;
        var caption = Strings.Caption(command.Id);
        var shortcut = Strings.ShortcutText(_model.Commands.PrimaryShortcut(command));
        button.Glyph = CommandIcons.For(command.Id);
        button.Text = shortcut.Length == 0 ? caption : _keysShowWords ? Strings.Format("keys", "button", shortcut, caption) : shortcut;
        // WinUI's own padding with words; without them, less, so the keys and Operations fit the smallest window.
        button.Padding = _keysShowWords ? new Thickness(11, 5, 11, 6) : new Thickness(8, 5, 8, 6);
        ToolTipService.SetToolTip(button, _keysShowWords ? null : caption);
        AutomationProperties.SetName(button, caption);
    }
}
