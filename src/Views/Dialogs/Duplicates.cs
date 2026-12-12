using System.Collections.Immutable;
using System.Text;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Syno.Files;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    // The last answers stay for the next question, as Total Commander keeps them.
    private bool _duplicatesByName;
    private bool _duplicatesBySize = true;
    private bool _duplicatesByContent = true;
    private int _duplicateKeep;
    private string _duplicateMask = "*";

    /// <summary>Asks for the folders to search with their subfolders, and what two copies share: the name, the size, the
    /// content, or several of them, as Total Commander's Find duplicate files asks. As in Total Commander's "Search in",
    /// a semicolon separates the folders.</summary>
    internal async Task<DuplicateSearch?> EditDuplicateSearchAsync(string folder)
    {
        var place = new TextBox
        {
            Header = Strings.Get("duplicates", "search_in"), Text = WithFolder(string.Empty, folder),
            AccessKey = Strings.Get("duplicates", "search_in_key"), IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(place, Strings.Get("duplicates", "search_in_tip"));
        AutomationProperties.SetAutomationId(place, "DuplicatesFolder");
        var browse = new ActionButton
        {
            Glyph = Segoe.FolderOpen, Text = Strings.Get("buttons", "browse"), IconOnly = true,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        AutomationProperties.SetName(browse, Strings.Get("duplicates", "browse_folder"));
        ToolTipService.SetToolTip(browse, Strings.Get("duplicates", "browse_folder_tip"));
        AutomationProperties.SetAutomationId(browse, "DuplicatesBrowse");
        var where = new Grid
        {
            ColumnSpacing = 12,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { place, browse },
        };
        Grid.SetColumn(browse, 1);
        browse.Click += (_, _) => _ = Work.ObserveAsync(AddBrowsedAsync());
        var name = new CheckBox
        {
            Content = Strings.Get("duplicates", "same_name"), AccessKey = Strings.Get("duplicates", "same_name_key"), IsChecked = _duplicatesByName,
        };
        var size = new CheckBox
        {
            Content = Strings.Get("duplicates", "same_size"), AccessKey = Strings.Get("duplicates", "same_size_key"), IsChecked = _duplicatesBySize,
        };
        var content = new CheckBox
        {
            Content = Strings.Get("duplicates", "same_content"), AccessKey = Strings.Get("duplicates", "same_content_key"),
            IsChecked = _duplicatesByContent,
        };
        ToolTipService.SetToolTip(content, Strings.Get("duplicates", "same_content_tip"));
        var dialog = new Dialog
        {
            Title = Strings.Caption(CommandId.FindDuplicates),
            Glyph = Segoe.Files,
            Content = Lines(where, name, size, content),
            PrimaryButtonText = Strings.Get("buttons", "find"),
            PrimaryGlyph = Segoe.Search,
            PrimaryToolTip = Strings.Get("duplicates", "find_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "FindDuplicatesDialog");
        place.Loaded += (_, _) => place.SelectAll();
        place.TextChanged += (_, _) => Check();
        name.Click += (_, _) => Check();
        size.Click += (_, _) => Check();
        content.Click += (_, _) =>
        {
            ShowSize();
            Check();
        };
        ShowSize();
        Check();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary || SearchedFolders(place.Text) is not { Invalid: null } searched)
            return null;

        _duplicatesByName = name.IsChecked == true;
        _duplicatesBySize = size.IsChecked == true;
        _duplicatesByContent = content.IsChecked == true;
        return new DuplicateSearch(searched.Folders, _duplicatesByName,
            _duplicatesByContent ? DuplicateContent.SameContent : _duplicatesBySize ? DuplicateContent.SameSize : DuplicateContent.Ignored);

        async Task AddBrowsedAsync()
        {
            if (place.XamlRoot?.ContentIslandEnvironment is not { } environment)
                return;
            var picked = (await new FolderPicker(environment.AppWindowId).PickSingleFolderAsync())?.Path;
            // A library or another shell folder has no path to search in.
            if (string.IsNullOrEmpty(picked))
                return;
            place.Text = WithFolder(place.Text, picked);
            place.Focus(FocusState.Programmatic);
            place.Select(place.Text.Length, 0);
        }

        // The same content is the same size too.
        void ShowSize()
        {
            if (content.IsChecked == true)
                size.IsChecked = true;
            size.IsEnabled = content.IsChecked != true;
        }

        void Check()
        {
            var folders = SearchedFolders(place.Text);
            var compares = name.IsChecked == true || size.IsChecked == true || content.IsChecked == true;
            dialog.IsPrimaryButtonEnabled = folders.Invalid is null && compares;
            dialog.Footer = folders.Invalid is { Length: > 0 } invalid
                    ? new DialogFooter.Detail(Strings.Format("duplicates", "not_full_path", invalid))
                : folders.Invalid is not null ? new DialogFooter.Detail(Strings.Get("duplicates", "enter_folder"))
                : !compares ? new DialogFooter.Detail(Strings.Get("duplicates", "choose_shared")) : null;
        }
    }

    /// <summary>The folders a "Search in" text names, separated by semicolons. A folder whose name holds a semicolon
    /// stands in quotes.</summary>
    /// <returns>The full paths; with <c>Invalid</c> the first part that names no full path, or an empty text when no
    /// folder is named.</returns>
    private static (ImmutableArray<string> Folders, string? Invalid) SearchedFolders(string text)
    {
        var folders = ImmutableArray.CreateBuilder<string>();
        var part = new StringBuilder();
        var quoted = false;
        foreach (var character in text.Append(';'))
        {
            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (character != ';' || quoted)
            {
                part.Append(character);
                continue;
            }
            var written = part.ToString().Trim();
            part.Clear();
            if (written.Length == 0)
                continue;
            if (FullFolder(written) is not { } folder)
                return ([], written);
            folders.Add(folder);
        }
        if (folders.Count == 0)
            return ([], string.Empty);
        return (folders.ToImmutable(), null);
    }

    /// <returns><paramref name="text"/> with <paramref name="folder"/> added at its end, unless it names the folder
    /// already.</returns>
    private static string WithFolder(string text, string folder)
    {
        var named = SearchedFolders(text).Folders;
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        if (named.Any(each => string.Equals(Path.TrimEndingDirectorySeparator(each), trimmed, StringComparison.OrdinalIgnoreCase)))
            return text;
        var written = folder.Contains(';') ? $"\"{folder}\"" : folder;
        var before = text.TrimEnd();
        return before.Length == 0 ? written : before.EndsWith(';') ? $"{before} {written}" : $"{before}; {written}";
    }

    /// <summary>Asks which copy of each group of duplicates stays unmarked, from Total Commander's choices by date, size,
    /// folder and name. <paramref name="folder"/> is offered for keeping the copies in one folder.</summary>
    internal async Task<DuplicateKeep?> EditDuplicateKeepAsync(string folder)
    {
        const int Newest = 0, Oldest = 1, Largest = 2, Smallest = 3, FirstByPath = 4, InFolder = 5, Unmatched = 6;
        var keep = new RadioButtons
        {
            Header = Strings.Get("duplicates", "keep"), AccessKey = Strings.Get("duplicates", "keep_key"),
            Items =
            {
                Strings.Get("duplicates", "keep_newest"), Strings.Get("duplicates", "keep_oldest"),
                Strings.Get("duplicates", "keep_largest"), Strings.Get("duplicates", "keep_smallest"),
                Strings.Get("duplicates", "keep_first_by_path"), Strings.Get("duplicates", "keep_in_folder"),
                Strings.Get("duplicates", "keep_unmatched"),
            },
            SelectedIndex = _duplicateKeep,
        };
        AutomationProperties.SetAutomationId(keep, "DuplicateKeep");
        var place = new TextBox
        {
            Header = Strings.Get("duplicates", "folder"), Text = folder, AccessKey = Strings.Get("duplicates", "folder_key"),
            IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(place, Strings.Get("duplicates", "keep_folder_tip"));
        AutomationProperties.SetAutomationId(place, "DuplicateKeepFolder");
        var names = new TextBox
        {
            Header = Strings.Get("dialogs", "names"), Text = _duplicateMask, PlaceholderText = "*.bak;*.tmp",
            AccessKey = Strings.Get("dialogs", "names_key"), IsSpellCheckEnabled = false,
        };
        ToolTipService.SetToolTip(names, Strings.Get("duplicates", "keep_unmatched_tip"));
        AutomationProperties.SetAutomationId(names, "DuplicateKeepMask");
        var dialog = new Dialog
        {
            Title = Strings.Caption(CommandId.SelectDuplicates),
            Glyph = Segoe.SquareCheck,
            Content = Lines(Sentence(Strings.Get("duplicates", "select_detail")), keep, place, names),
            PrimaryButtonText = Strings.Get("duplicates", "select"),
            PrimaryGlyph = Segoe.SquareCheck,
            PrimaryToolTip = Strings.Get("duplicates", "select_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "SelectDuplicatesDialog");
        keep.SelectionChanged += (_, _) => Check();
        place.TextChanged += (_, _) => Check();
        names.TextChanged += (_, _) => Check();
        Check();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;

        _duplicateKeep = keep.SelectedIndex;
        if (_duplicateKeep == Unmatched)
            _duplicateMask = names.Text;
        return _duplicateKeep switch
        {
            Newest => new DuplicateKeep.Newest(),
            Oldest => new DuplicateKeep.Oldest(),
            Largest => new DuplicateKeep.Largest(),
            Smallest => new DuplicateKeep.Smallest(),
            FirstByPath => new DuplicateKeep.FirstByPath(),
            InFolder => FullFolder(place.Text) is { } kept ? new DuplicateKeep.InFolder(kept) : null,
            _ => NameMask.Parse(names.Text) is { } mask ? new DuplicateKeep.Unmatched(mask) : null
        };

        void Check()
        {
            var inFolder = keep.SelectedIndex == InFolder;
            var unmatched = keep.SelectedIndex == Unmatched;
            place.Visibility = inFolder ? Visibility.Visible : Visibility.Collapsed;
            names.Visibility = unmatched ? Visibility.Visible : Visibility.Collapsed;
            var folderValid = !inFolder || FullFolder(place.Text) is not null;
            var maskValid = !unmatched || NameMask.Parse(names.Text) is not null;
            dialog.IsPrimaryButtonEnabled = keep.SelectedIndex >= 0 && folderValid && maskValid;
            dialog.Footer = !folderValid ? new DialogFooter.Detail(Strings.Get("duplicates", "enter_folder"))
                : !maskValid ? new DialogFooter.Detail(Strings.Get("dialogs", "enter_mask")) : null;
        }
    }

    /// <summary>The full path the text names, without reading the disk; null when it names none.</summary>
    private static string? FullFolder(string text)
    {
        text = text.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(text))
            return null;
        try
        {
            return Path.GetFullPath(text);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
