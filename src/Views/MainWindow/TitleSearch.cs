using Microsoft.UI.Xaml;
using Syno.SyCo.Commands;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

// The title bar search: its place in the caption, and what its choices do.
public sealed partial class MainWindow
{
    // TinyTorrent2's caption search has the same widths.
    private const double SearchMinWidth = 200;
    private const double SearchMaxWidth = 320;
    private const double SearchMargin = 8;

    private readonly TitleSearch _titleSearch;

    // In a window too narrow for the menus and the box, the box takes the menus' place while the person uses it.
    private bool _searchTakesMenus;
    private double _menusWidth;

    private void InitializeTitleSearch()
    {
        SearchBox.Find = text => _titleSearch.Find(text, SearchTarget());
        SearchBox.KeysOf = command => Strings.ShortcutText(_model.Commands.PrimaryShortcut(command));
        SearchBox.Chosen += Take;
        SearchBox.Cancelled += () => FocusPage(_model.Page);
        SearchBox.Left += () =>
        {
            if (!_searchTakesMenus)
                return;
            _searchTakesMenus = false;
            QueueCaptionUpdate();
        };
        SearchButton.Click += (_, _) => OpenTitleSearch();
    }

    // The folder tree keeps its place while the person searches, so a command acts on its folder, as a key does there.
    private CommandTarget? SearchTarget() =>
        _model.Page == PageId.Commander ? _commander.TreeTarget(_commanderFocus) : null;

    private void OpenTitleSearch()
    {
        if (_isClosing)
            return;
        if (SearchBox.Visibility == Visibility.Collapsed)
        {
            _searchTakesMenus = true;
            PlaceTitleSearch();
            // The box gets the menus' room only after the layout without them.
            Root.UpdateLayout();
            PlaceTitleSearch();
            Root.UpdateLayout();
        }
        SearchBox.Open();
        QueueCaptionUpdate();
    }

    private void Take(TitleSearchChoice choice)
    {
        var target = SearchTarget();
        // The page has the keyboard before the command runs, so a dialog or a menu gives it back there.
        FocusPage(_model.Page);
        switch (choice)
        {
            case TitleSearchChoice.Run run:
                _titleSearch.Remember(run.Command.Id);
                run.Command.Execute(target);
                break;
            case TitleSearchChoice.OpenFolder folder:
                _model.Show(PageId.Commander);
                _ = Work.ObserveAsync(_model.Commander.ActiveTab.NavigateAsync(folder.Path));
                break;
            case TitleSearchChoice.SearchFiles files:
                _model.Show(PageId.Search);
                _search!.Find(files.Text);
                break;
        }
    }

    /// <summary>Centres the box in the window, between the menus and the buttons at the right, or shows its button alone.</summary>
    private void PlaceTitleSearch()
    {
        var showsMenus = Menus.Visibility == Visibility.Visible;
        if (showsMenus)
            _menusWidth = Menus.ActualWidth;
        var start = LeftInset.Width.Value + CaptionStart.ActualWidth;
        var end = Caption.ActualWidth - RightInset.Width.Value - LanguageButton.Width - ThemeButton.Width;
        var isNarrow = end - (showsMenus ? start : start + _menusWidth) - 2 * SearchMargin < SearchMinWidth;
        var takesMenus = isNarrow && _searchTakesMenus;

        Menus.Visibility = takesMenus ? Visibility.Collapsed : Visibility.Visible;
        SearchBox.Visibility = isNarrow && !takesMenus ? Visibility.Collapsed : Visibility.Visible;
        SearchButton.Visibility = isNarrow && !takesMenus ? Visibility.Visible : Visibility.Collapsed;

        var room = Math.Max(0, end - start - 2 * SearchMargin);
        SearchBox.Width = Math.Min(room, SearchMaxWidth);
        var offset = Math.Clamp((Caption.ActualWidth - SearchBox.Width) / 2 - start - SearchMargin, 0, room - SearchBox.Width);
        SearchBox.Margin = new Thickness(SearchMargin + offset, 0, 0, 0);
    }
}
