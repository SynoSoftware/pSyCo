using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    private static readonly (FileAttributes Attribute, string Name, string AccessKey)[] ChangeableAttributes =
    [
        (FileAttributes.ReadOnly, "Read-only", "R"),
        (FileAttributes.Hidden, "Hidden", "H"),
        (FileAttributes.System, "System", "S"),
        (FileAttributes.Archive, "Archive", "A"),
    ];

    /// <summary>
    /// Asks which attributes to set or clear and whether to set the modified date and time. Each box starts with
    /// the marked entries' state, or filled when they differ. A box the person does not click changes nothing,
    /// so the state shown for the marked entries never spreads to what is inside their folders.
    /// </summary>
    internal async Task<AttributeChange?> EditAttributesAsync(AttributesPrompt prompt)
    {
        var grid = new Grid
        {
            ColumnSpacing = 24,
            RowSpacing = 4,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() },
            RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto } },
        };
        var boxes = new List<(FileAttributes Attribute, CheckBox Box)>();
        var clicked = new HashSet<CheckBox>();
        foreach (var (attribute, label, key) in ChangeableAttributes)
        {
            var box = new CheckBox { Content = label, AccessKey = key, IsThreeState = true, IsChecked = prompt.Shared(attribute) };
            ToolTipService.SetToolTip(box, "A check sets it, an empty box clears it, a filled box leaves it as it is.");
            AutomationProperties.SetAutomationId(box, $"Attribute{attribute}");
            Grid.SetRow(box, boxes.Count / 2);
            Grid.SetColumn(box, boxes.Count % 2);
            grid.Children.Add(box);
            boxes.Add((attribute, box));
        }

        var now = DateTime.Now;
        var setDate = new CheckBox { Content = "Set modified date and time", AccessKey = "M" };
        AutomationProperties.SetAutomationId(setDate, "SetModified");
        var date = new CalendarDatePicker
        {
            Header = "Date", AccessKey = "D", Date = new DateTimeOffset(now.Date), IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var time = new TimePicker
        {
            Header = "Time", AccessKey = "T", SelectedTime = new TimeSpan(now.Hour, now.Minute, 0), IsEnabled = false,
        };
        var when = new Grid
        {
            ColumnSpacing = 12,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { date, time },
        };
        Grid.SetColumn(time, 1);

        var contents = new CheckBox
        {
            Content = "Include the contents of folders", AccessKey = "I",
            Visibility = prompt.HasFolders ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(contents,
            "Also change every file and folder inside the marked folders. A link to another folder is changed but not entered.");
        AutomationProperties.SetAutomationId(contents, "IncludeContents");

        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry] ? $"Attributes of “{entry.Name}”" : $"Attributes of {prompt.Entries.Length:N0} items",
            Glyph = Segoe.Tag,
            Content = Lines(Fact(prompt.Folder.Path), grid, setDate, when, contents),
            PrimaryButtonText = "Apply",
            PrimaryGlyph = Segoe.Tag,
            PrimaryToolTip = "Change the attributes you clicked, and the date if it is set",
        };
        AutomationProperties.SetAutomationId(dialog, "AttributesDialog");
        foreach (var (_, box) in boxes)
        {
            box.Click += (_, _) =>
            {
                clicked.Add(box);
                Check();
            };
        }
        setDate.Click += (_, _) =>
        {
            date.IsEnabled = time.IsEnabled = setDate.IsChecked == true;
            Check();
        };
        date.DateChanged += (_, _) => Check();
        time.SelectedTimeChanged += (_, _) => Check();
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? Read() : null;

        AttributeChange Read()
        {
            FileAttributes set = 0;
            FileAttributes clear = 0;
            foreach (var (attribute, box) in boxes)
            {
                if (!clicked.Contains(box))
                    continue;
                if (box.IsChecked == true)
                    set |= attribute;
                else if (box.IsChecked == false)
                    clear |= attribute;
            }
            DateTimeOffset? modified = setDate.IsChecked == true && date.Date is { } day && time.SelectedTime is { } clock
                ? new DateTimeOffset(DateTime.SpecifyKind(day.Date + clock, DateTimeKind.Local))
                : null;
            return new AttributeChange(set, clear, modified, prompt.HasFolders && contents.IsChecked == true);
        }

        void Check()
        {
            var incomplete = setDate.IsChecked == true && (date.Date is null || time.SelectedTime is null);
            var unchanged = Read().ChangesNothing;
            dialog.IsPrimaryButtonEnabled = !incomplete && !unchanged;
            dialog.Footer = incomplete ? new DialogFooter.Detail("Choose a date and a time.")
                : unchanged ? new DialogFooter.Detail("Click an attribute or set the date.") : null;
        }
    }
}
