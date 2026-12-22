using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

internal sealed partial class Dialogs
{
    private static (FileAttributes Attribute, string Name, string AccessKey)[] ChangeableAttributes() =>
    [
        (FileAttributes.ReadOnly, Strings.Get("attributes", "read_only"), Strings.Get("attributes", "read_only_key")),
        (FileAttributes.Hidden, Strings.Get("attributes", "hidden"), Strings.Get("attributes", "hidden_key")),
        (FileAttributes.System, Strings.Get("attributes", "system"), Strings.Get("attributes", "system_key")),
        (FileAttributes.Archive, Strings.Get("attributes", "archive"), Strings.Get("attributes", "archive_key")),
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
        foreach (var (attribute, label, key) in ChangeableAttributes())
        {
            var box = new CheckBox { Content = label, AccessKey = key, IsThreeState = true, IsChecked = prompt.Shared(attribute) };
            ToolTipService.SetToolTip(box, Strings.Get("attributes", "box_tip"));
            AutomationProperties.SetAutomationId(box, $"Attribute{attribute}");
            Grid.SetRow(box, boxes.Count / 2);
            Grid.SetColumn(box, boxes.Count % 2);
            grid.Children.Add(box);
            boxes.Add((attribute, box));
        }

        var now = DateTime.Now;
        var setDate = new CheckBox { Content = Strings.Get("attributes", "set_modified"), AccessKey = Strings.Get("attributes", "set_modified_key") };
        AutomationProperties.SetAutomationId(setDate, "SetModified");
        var date = new CalendarDatePicker
        {
            Header = Strings.Get("attributes", "date"), AccessKey = Strings.Get("attributes", "date_key"), Date = new DateTimeOffset(now.Date),
            IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var time = new TimePicker
        {
            Header = Strings.Get("attributes", "time"), AccessKey = Strings.Get("attributes", "time_key"),
            SelectedTime = new TimeSpan(now.Hour, now.Minute, 0), IsEnabled = false,
        };
        // Copies the date and time of the entry under the cursor, as gozler-ui does. The time box shows minutes, so
        // the copied value keeps its seconds while the boxes still show it.
        DateTimeOffset? copied = null;
        var copyDate = new ActionButton
        {
            Glyph = Segoe.CalendarClock, Text = Strings.Get("attributes", "copy_date"), AccessKey = Strings.Get("attributes", "copy_date_key"),
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = prompt.Cursor is null ? Visibility.Collapsed : Visibility.Visible,
            IsEnabled = prompt.Cursor?.Modified is not null,
        };
        ToolTipService.SetToolTip(copyDate, prompt.Cursor is not { } cursor ? null
            : cursor.Modified is null ? Strings.Format("attributes", "date_unknown", cursor.Name)
            : Strings.Format("attributes", "copy_date_tip", cursor.Name));
        AutomationProperties.SetAutomationId(copyDate, "CopyCursorDate");
        var when = new Grid
        {
            ColumnSpacing = 12,
            ColumnDefinitions =
            {
                new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto },
            },
            Children = { date, time, copyDate },
        };
        Grid.SetColumn(time, 1);
        Grid.SetColumn(copyDate, 2);

        var contents = new CheckBox
        {
            Content = Strings.Get("attributes", "include_contents"), AccessKey = Strings.Get("attributes", "include_contents_key"),
            Visibility = prompt.HasFolders ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(contents, Strings.Get("attributes", "include_contents_tip"));
        AutomationProperties.SetAutomationId(contents, "IncludeContents");

        var dialog = new Dialog
        {
            Title = prompt.Entries is [var entry]
                ? Strings.Format("attributes", "title_named", entry.Name) : Strings.Format("attributes", "title_many", prompt.Entries.Length),
            Glyph = Segoe.Tag,
            Content = Lines(prompt.Folders > 1 ? Fact(Strings.Format("operations", "from_folders", prompt.Folders)) : PathFact(prompt.Folder.Path),
                grid, setDate, when, contents),
            PrimaryButtonText = Strings.Get("buttons", "apply"),
            PrimaryGlyph = Segoe.Tag,
            PrimaryToolTip = Strings.Get("attributes", "apply_tip"),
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
        copyDate.Click += (_, _) =>
        {
            if (prompt.Cursor?.Modified is not { } modified)
                return;
            var local = modified.ToLocalTime();
            copied = local;
            setDate.IsChecked = true;
            date.IsEnabled = time.IsEnabled = true;
            date.Date = new DateTimeOffset(local.Date);
            time.SelectedTime = new TimeSpan(local.Hour, local.Minute, 0);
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
                ? copied is { } exact && exact.Date == day.Date && new TimeSpan(exact.Hour, exact.Minute, 0) == clock
                    ? exact
                    : new DateTimeOffset(DateTime.SpecifyKind(day.Date + clock, DateTimeKind.Local))
                : null;
            return new AttributeChange(set, clear, modified, prompt.HasFolders && contents.IsChecked == true);
        }

        void Check()
        {
            var incomplete = setDate.IsChecked == true && (date.Date is null || time.SelectedTime is null);
            var unchanged = Read().ChangesNothing;
            dialog.IsPrimaryButtonEnabled = !incomplete && !unchanged;
            dialog.Footer = incomplete ? new DialogFooter.Detail(Strings.Get("attributes", "choose_date"))
                : unchanged ? new DialogFooter.Detail(Strings.Get("attributes", "choose_change")) : null;
        }
    }
}
