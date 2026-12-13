using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Commands;
using Syno.SyCo.ViewModels;
using Windows.Foundation;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>
/// The search box in the title bar with its list of choices. The keyboard stays in the box: the arrow keys move through
/// the list, Enter takes the selected row and Esc leaves.
/// </summary>
public sealed partial class TitleSearchBox : UserControl
{
    private const double ListWidth = 420;
    private const double ListGap = 4;
    private const double WindowMargin = 8;

    public TitleSearchBox()
    {
        InitializeComponent();
        Box.TextChanged += (_, _) =>
        {
            KeyHint.Visibility = Box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            // Clearing the box after a choice reports here later, when the list is closed.
            if (Box.FocusState != FocusState.Unfocused && (Results.IsOpen || Box.Text.Length > 0))
                ShowChoices();
        };
        // The box handles its own presses, so this takes handled events too. Tab alone opens no list.
        Box.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => ShowChoices()), handledEventsToo: true);
        Box.PreviewKeyDown += OnKeyDown;
        Box.LostFocus += (_, _) =>
        {
            Results.IsOpen = false;
            Left?.Invoke();
        };
        Rows.ItemClick += (_, args) => Take((TitleSearchRow)args.ClickedItem);
        Rows.ContainerContentChanging += (_, args) =>
        {
            var row = (TitleSearchRow)args.Item;
            args.ItemContainer.IsEnabled = row.CanTake;
            AutomationProperties.SetName(args.ItemContainer, row.Name);
        };
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    internal Func<string, TitleSearchAnswer>? Find { get; set; }

    /// <summary>The key a command has, as its row shows it.</summary>
    internal Func<Command, string>? KeysOf { get; set; }

    internal event Action<TitleSearchChoice>? Chosen;

    /// <summary>The person pressed Esc, so the page takes the keyboard back.</summary>
    internal event Action? Cancelled;

    /// <summary>The box lost the keyboard, whatever the reason.</summary>
    internal event Action? Left;

    /// <summary>Shows the key that reaches the box at the end of the empty box.</summary>
    internal void ShowKey(string key) => KeyHint.Text = key;

    internal void Open()
    {
        Box.Focus(FocusState.Keyboard);
        Box.SelectAll();
        ShowChoices();
    }

    private void ShowChoices()
    {
        if (Find is not { } find || KeysOf is not { } keysOf)
            return;
        var answer = find(Box.Text);
        var isTyped = answer.Files is not null;
        List<TitleSearchSection> sections = [];
        Add(isTyped ? Strings.Get("title_search", "commands") : Strings.Get("title_search", "recent_commands"),
            answer.Commands.Select(choice => new TitleSearchRow(choice,
                CommandIcons.For(choice.Command.Id) is { Length: > 0 } icon ? icon : Segoe.ChevronRight,
                Strings.MenuText(choice.Command.Id), keysOf(choice.Command), choice.IsAvailable)));
        Add(isTyped ? Strings.Get("title_search", "folders") : Strings.Get("title_search", "recent_folders"),
            answer.Folders.Select(static choice => new TitleSearchRow(choice, Segoe.Folder, choice.Path, string.Empty, canTake: true)));
        if (answer.Files is { } files)
            Add(Strings.Get("title_search", "files"),
                [new TitleSearchRow(files, Segoe.Search, Strings.Format("title_search", "search_files", files.Text), string.Empty, canTake: true)]);

        Sections.Source = sections;
        Place();
        Results.IsOpen = sections.Count > 0;
        Rows.SelectedIndex = -1;
        Move(1, announces: false);

        void Add(string heading, IEnumerable<TitleSearchRow> rows)
        {
            var section = new TitleSearchSection(heading, rows);
            if (section.Count > 0)
                sections.Add(section);
        }
    }

    // Centred under the box, inside the window.
    private void Place()
    {
        if (XamlRoot is not { } root)
            return;
        var width = Math.Min(ListWidth, root.Size.Width - 2 * WindowMargin);
        var box = TransformToVisual(null).TransformPoint(new Point());
        var left = Math.Clamp(box.X + (ActualWidth - width) / 2, WindowMargin, root.Size.Width - width - WindowMargin);
        Surface.Width = width;
        Surface.MaxHeight = Math.Max(0, root.Size.Height - box.Y - ActualHeight - ListGap - WindowMargin);
        Results.HorizontalOffset = left - box.X;
        Results.VerticalOffset = ActualHeight + ListGap;
    }

    /// <summary>Selects the next row in the direction that the person can take, and starts again at the other end.</summary>
    private void Move(int step, bool announces = true)
    {
        var count = Rows.Items.Count;
        var index = Rows.SelectedIndex < 0 && step < 0 ? 0 : Rows.SelectedIndex;
        for (var tried = 0; tried < count; tried++)
        {
            index = (index + step + count) % count;
            if (Rows.Items[index] is not TitleSearchRow { CanTake: true } row)
                continue;
            Rows.SelectedIndex = index;
            Rows.ScrollIntoView(row);
            // The keyboard stays in the box, so Narrator hears of the selected row only here.
            if (announces)
                FrameworkElementAutomationPeer.FromElement(Box)?.RaiseNotificationEvent(AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent, row.Name, "TitleSearchRow");
            return;
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case VirtualKey.Down or VirtualKey.Up when Results.IsOpen:
                Move(args.Key == VirtualKey.Down ? 1 : -1);
                break;
            case VirtualKey.Down:
                ShowChoices();
                break;
            case VirtualKey.Enter:
                if (Results.IsOpen && Rows.SelectedItem is TitleSearchRow row)
                    Take(row);
                break;
            case VirtualKey.Escape:
                Box.Text = string.Empty;
                Cancelled?.Invoke();
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private void Take(TitleSearchRow row)
    {
        Box.Text = string.Empty;
        Results.IsOpen = false;
        Chosen?.Invoke(row.Choice);
    }
}

/// <summary>A heading of the title bar search's list with its rows.</summary>
public sealed partial class TitleSearchSection(string heading, IEnumerable<TitleSearchRow> rows) : List<TitleSearchRow>(rows)
{
    public string Heading { get; } = heading;
}

public sealed class TitleSearchRow(TitleSearchChoice choice, string glyph, string text, string keys, bool canTake)
{
    internal TitleSearchChoice Choice { get; } = choice;
    public string Glyph { get; } = glyph;
    public string Text { get; } = text;
    public string Keys { get; } = keys;
    internal bool CanTake { get; } = canTake;

    /// <summary>The row as Narrator reads it.</summary>
    internal string Name => Keys.Length == 0 ? Text : Strings.WithShortcut(Text, Keys);
}
