using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    // The last answers stay for the next question, as Total Commander keeps them.
    private bool _duplicatesByName;
    private bool _duplicatesBySize = true;
    private bool _duplicatesByContent = true;
    private int _duplicateKeep;

    /// <summary>Asks for the folder to search with its subfolders, and what two copies share: the name, the size, the
    /// content, or several of them, as Total Commander's Find duplicate files asks.</summary>
    internal async Task<DuplicateSearch?> EditDuplicateSearchAsync(string folder)
    {
        var place = new TextBox
        {
            Header = Strings.Get("duplicates", "folder"), Text = folder, AccessKey = Strings.Get("duplicates", "folder_key"),
            IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(place, "DuplicatesFolder");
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
            Content = Lines(place, name, size, content),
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
        if (await ShowAsync(dialog) != ContentDialogResult.Primary || FullFolder(place.Text) is not { } searched)
            return null;

        _duplicatesByName = name.IsChecked == true;
        _duplicatesBySize = size.IsChecked == true;
        _duplicatesByContent = content.IsChecked == true;
        return new DuplicateSearch([searched], _duplicatesByName,
            _duplicatesByContent ? DuplicateContent.SameContent : _duplicatesBySize ? DuplicateContent.SameSize : DuplicateContent.Ignored);

        // The same content is the same size too.
        void ShowSize()
        {
            if (content.IsChecked == true)
                size.IsChecked = true;
            size.IsEnabled = content.IsChecked != true;
        }

        void Check()
        {
            var valid = FullFolder(place.Text) is not null;
            var compares = name.IsChecked == true || size.IsChecked == true || content.IsChecked == true;
            dialog.IsPrimaryButtonEnabled = valid && compares;
            dialog.Footer = !valid ? new DialogFooter.Detail(Strings.Get("duplicates", "enter_folder"))
                : !compares ? new DialogFooter.Detail(Strings.Get("duplicates", "choose_shared")) : null;
        }
    }

    /// <summary>Asks which copy of each group of duplicates stays unmarked. <paramref name="folder"/> is offered for
    /// keeping the copies in one folder.</summary>
    internal async Task<DuplicateKeep?> EditDuplicateKeepAsync(string folder)
    {
        const int Newest = 0, Oldest = 1, FirstByPath = 2, InFolder = 3;
        var keep = new RadioButtons
        {
            Header = Strings.Get("duplicates", "keep"), AccessKey = Strings.Get("duplicates", "keep_key"),
            Items =
            {
                Strings.Get("duplicates", "keep_newest"), Strings.Get("duplicates", "keep_oldest"),
                Strings.Get("duplicates", "keep_first_by_path"), Strings.Get("duplicates", "keep_in_folder"),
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
        var dialog = new Dialog
        {
            Title = Strings.Caption(CommandId.SelectDuplicates),
            Glyph = Segoe.SquareCheck,
            Content = Lines(Sentence(Strings.Get("duplicates", "select_detail")), keep, place),
            PrimaryButtonText = Strings.Get("duplicates", "select"),
            PrimaryGlyph = Segoe.SquareCheck,
            PrimaryToolTip = Strings.Get("duplicates", "select_tip"),
        };
        AutomationProperties.SetAutomationId(dialog, "SelectDuplicatesDialog");
        keep.SelectionChanged += (_, _) => Check();
        place.TextChanged += (_, _) => Check();
        Check();
        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;

        _duplicateKeep = keep.SelectedIndex;
        return _duplicateKeep switch
        {
            Newest => new DuplicateKeep.Newest(),
            Oldest => new DuplicateKeep.Oldest(),
            FirstByPath => new DuplicateKeep.FirstByPath(),
            _ => FullFolder(place.Text) is { } kept ? new DuplicateKeep.InFolder(kept) : null
        };

        void Check()
        {
            var inFolder = keep.SelectedIndex == InFolder;
            place.Visibility = inFolder ? Visibility.Visible : Visibility.Collapsed;
            var valid = !inFolder || FullFolder(place.Text) is not null;
            dialog.IsPrimaryButtonEnabled = keep.SelectedIndex >= 0 && valid;
            dialog.Footer = valid ? null : new DialogFooter.Detail(Strings.Get("duplicates", "enter_folder"));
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
