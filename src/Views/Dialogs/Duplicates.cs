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
        var place = new TextBox { Header = "Folder", Text = folder, AccessKey = "F", IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(place, "DuplicatesFolder");
        var name = new CheckBox { Content = "Same name", AccessKey = "N", IsChecked = _duplicatesByName };
        var size = new CheckBox { Content = "Same size", AccessKey = "S", IsChecked = _duplicatesBySize };
        var content = new CheckBox { Content = "Same content", AccessKey = "C", IsChecked = _duplicatesByContent };
        ToolTipService.SetToolTip(content,
            "Reads the files that share a size, so the copies are certainly the same. Empty files are left out.");
        var dialog = new Dialog
        {
            Title = "Find duplicates",
            Glyph = Segoe.Files,
            Content = Lines(place, name, size, content),
            PrimaryButtonText = "Find",
            PrimaryGlyph = Segoe.Search,
            PrimaryToolTip = "Show the files of this folder and its subfolders that have a copy, the copies of each file together",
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
            dialog.Footer = !valid ? new DialogFooter.Detail("Enter a folder’s full path.")
                : !compares ? new DialogFooter.Detail("Choose what the copies share.") : null;
        }
    }

    /// <summary>Asks which copy of each group of duplicates stays unmarked. <paramref name="folder"/> is offered for
    /// keeping the copies in one folder.</summary>
    internal async Task<DuplicateKeep?> EditDuplicateKeepAsync(string folder)
    {
        const int Newest = 0, Oldest = 1, FirstByPath = 2, InFolder = 3;
        var keep = new RadioButtons
        {
            Header = "Keep", AccessKey = "K",
            Items = { "The newest copy", "The oldest copy", "The first copy by path", "The copies in a folder" },
            SelectedIndex = _duplicateKeep,
        };
        AutomationProperties.SetAutomationId(keep, "DuplicateKeep");
        var place = new TextBox { Header = "Folder", Text = folder, AccessKey = "F", IsSpellCheckEnabled = false };
        ToolTipService.SetToolTip(place, "Copies in this folder and its subfolders stay. A group with no copy here keeps its newest.");
        AutomationProperties.SetAutomationId(place, "DuplicateKeepFolder");
        var dialog = new Dialog
        {
            Title = "Select duplicates",
            Glyph = Segoe.SquareCheck,
            Content = Lines(Sentence("Marks the other copies of each group. Nothing is deleted until you press Delete."), keep, place),
            PrimaryButtonText = "Select",
            PrimaryGlyph = Segoe.SquareCheck,
            PrimaryToolTip = "Mark every copy but the kept ones in each group",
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
            dialog.Footer = valid ? null : new DialogFooter.Detail("Enter a folder’s full path.");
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
