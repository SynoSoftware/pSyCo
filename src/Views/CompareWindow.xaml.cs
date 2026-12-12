using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Windows.Storage.Pickers;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// Compare by content: two files side by side, the rows that differ marked, in a top-level window
/// that no window owns, as the Viewer is. Several can be open. A window that a command line opened
/// has no main window, and its process ends when it closes. A window with unsaved changes asks
/// before it closes.
/// </summary>
public sealed partial class CompareWindow : Window
{
    // Windows scrolls 3 rows for each 120 units of the wheel.
    private const int WheelPerRow = 40;

    private static readonly List<CompareWindow> s_open = [];

    private readonly Window? _main;
    private readonly Dialogs _dialogs;
    private readonly List<(RadioMenuFlyoutItem Item, CompareSide Side, ViewerEncoding Encoding)> _encodingItems = [];
    private readonly List<MenuFlyoutSubItem> _otherCodePages = [];
    private readonly Rectangle _leftCaret = NewCaret();
    private readonly Rectangle _rightCaret = NewCaret();
    private readonly MenuFlyoutItem _resyncItem = new();
    private readonly MenuFlyoutItem _clearResyncItem = new();
    private (CompareRowEdit Edit, TextBox Box)? _editor;
    private double _lineHeight;
    private int _wheel;
    private bool _activatesMain = true;
    private bool _isAskingClose;
    private bool _mayClose;
    private bool _isClosed;

    private CompareWindow(CompareDocument model, Window? main)
    {
        _main = main;
        Model = model;
        InitializeComponent();
        Title = Model.Title;
        _dialogs = new Dialogs(Root);
        // The caret's outline draws under the text, above the bands of the rows that differ.
        LeftSide.Children.Insert(1, _leftCaret);
        RightSide.Children.Insert(1, _rightCaret);
        BuildEncodingMenu(LeftEncodingMenu, CompareSide.Left);
        BuildEncodingMenu(RightEncodingMenu, CompareSide.Right);
        ApplyText();
        Strings.Changed += ApplyText;

        Model.PropertyChanged += OnModelChanged;
        Root.Loaded += OnLoaded;
        Root.PreviewKeyDown += OnKeyDown;
        LeftDocument.SizeChanged += (_, _) => ResizeDocument();
        // A press of either mouse button puts the caret first, so the menu acts on the line the person pointed at.
        var sideMenu = new MenuFlyout();
        _resyncItem.Click += (_, _) => _ = Work.ObserveAsync(ResyncAsync());
        _clearResyncItem.Command = Model.ClearResync;
        sideMenu.Items.Add(_resyncItem);
        sideMenu.Items.Add(_clearResyncItem);
        // The scroll viewers handle the wheel for panning, so their handled events are observed too.
        foreach (var (document, side) in new[] { (LeftDocument, CompareSide.Left), (RightDocument, CompareSide.Right) })
        {
            document.ContextFlyout = sideMenu;
            document.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
            document.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) => OnPressed(side, args)), true);
            document.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, _) => BeginEdit()), true);
            document.GotFocus += (_, _) => Model.FocusSide(side);
            document.CharacterReceived += OnCharacterReceived;
        }
        Scroller.Scroll += OnScroll;
        AddKey(VirtualKey.Down, VirtualKeyModifiers.Menu, () => Model.Next.Execute(null));
        AddKey(VirtualKey.Up, VirtualKeyModifiers.Menu, () => Model.Previous.Execute(null));
        AddKey(VirtualKey.Left, VirtualKeyModifiers.Menu, () => Copy(CompareSide.Right));
        AddKey(VirtualKey.Right, VirtualKeyModifiers.Menu, () => Copy(CompareSide.Left));
        SaveChangesItem.Click += (_, _) => _ = Work.ObserveAsync(SaveChangesAsync());
        SaveLeftItem.Click += (_, _) => _ = Work.ObserveAsync(SaveSideAsync(CompareSide.Left));
        SaveRightItem.Click += (_, _) => _ = Work.ObserveAsync(SaveSideAsync(CompareSide.Right));
        SaveLeftAsItem.Click += (_, _) => _ = Work.ObserveAsync(SaveSideAsAsync(CompareSide.Left));
        SaveRightAsItem.Click += (_, _) => _ = Work.ObserveAsync(SaveSideAsAsync(CompareSide.Right));
        FindButton.Click += (_, _) => ShowFind();
        FindNextButton.Click += (_, _) => Find(forward: true);
        FindPreviousButton.Click += (_, _) => Find(forward: false);
        CloseFindButton.Click += (_, _) => HideFind();
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
    }

    internal CompareDocument Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>
    /// Sets the captions that code builds: the tooltips with a key, the encoding menus and the document's text. The
    /// XAML's fixed captions follow the language through their bindings.
    /// </summary>
    private void ApplyText()
    {
        SetTip(PreviousButton, Strings.Get("compare", "previous_difference"), VirtualKey.Up, VirtualKeyModifiers.Menu);
        SetTip(NextButton, Strings.Get("compare", "next_difference"), VirtualKey.Down, VirtualKeyModifiers.Menu);
        SetTip(EditBox, Strings.Get("compare", "edit_tip"), VirtualKey.F6);
        SetTip(CopyLeftButton, Strings.Get("compare", "copy_to_left"), VirtualKey.Left, VirtualKeyModifiers.Menu);
        SetTip(CopyRightButton, Strings.Get("compare", "copy_to_right"), VirtualKey.Right, VirtualKeyModifiers.Menu);
        SetTip(UndoButton, Strings.Get("compare", "undo_tip"), VirtualKey.Z, VirtualKeyModifiers.Control);
        SetTip(RedoButton, Strings.Get("compare", "redo_tip"), VirtualKey.Y, VirtualKeyModifiers.Control);
        SetTip(FindButton, Strings.Get("compare", "find_tip"), VirtualKey.F, VirtualKeyModifiers.Control);
        SetTip(FindPreviousButton, Strings.Get("viewer", "find_previous"), VirtualKey.F3, VirtualKeyModifiers.Shift);
        ToolTipService.SetToolTip(FindNextButton, Strings.WithShortcut(Strings.Get("viewer", "find_next"),
            Strings.Format("keys", "or", Strings.ShortcutText(VirtualKey.F3), Strings.ShortcutText(VirtualKey.Enter))));
        SetTip(CloseFindButton, Strings.Get("viewer", "close_find"), VirtualKey.Escape);
        SaveChangesItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.S, VirtualKeyModifiers.Control);
        SwapItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.U, VirtualKeyModifiers.Control);
        _resyncItem.Text = Strings.Get("compare", "resync");
        _resyncItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.R, VirtualKeyModifiers.Control);
        ToolTipService.SetToolTip(_resyncItem, Strings.Get("compare", "resync_tip"));
        _clearResyncItem.Text = Strings.Get("compare", "clear_resync");
        foreach (var other in _otherCodePages)
            other.Text = Strings.Get("viewer", "other_code_pages");
        foreach (var (item, _, encoding) in _encodingItems)
            item.Text = ViewerWindow.EncodingText(encoding);
        ShowEncodings();
        if (_editor is { } open)
            NameEditor(open.Edit.Side, open.Box);
        Model.RefreshText();
    }

    private static void SetTip(DependencyObject control, string caption, VirtualKey key,
        VirtualKeyModifiers modifiers = VirtualKeyModifiers.None) =>
        ToolTipService.SetToolTip(control, Strings.WithShortcut(caption, Strings.ShortcutText(key, modifiers)));

    /// <summary>Opens a Compare window of two files beside the main window, below and to the right of the last one.</summary>
    /// <param name="main">The window that activates when this one closes.</param>
    internal static void Open(CompareTargets.Pair pair, Window main)
    {
        var window = new CompareWindow(new CompareDocument(pair), main);
        ToolWindow.FollowTheme(window, main);
        if (s_open.Count == 0)
            ToolWindow.Place(window, main, 1040, 600);
        else
        {
            var last = s_open[^1].AppWindow;
            var step = last.TitleBar.Height > 0 ? last.TitleBar.Height : 32;
            window.AppWindow.MoveAndResize(new RectInt32(last.Position.X + step, last.Position.Y + step,
                last.Size.Width, last.Size.Height));
        }
        s_open.Add(window);
        window.Activate();
    }

    /// <summary>
    /// Opens the only window of a process that a command line started, as Git's difftool starts its
    /// tool: the process ends when the window closes, and the tool's temporary files go with it.
    /// </summary>
    /// <param name="startNotice">What the command line held that pSyCo could not use.</param>
    internal static void OpenAlone(CompareTargets.Pair pair, string? startNotice)
    {
        var window = new CompareWindow(new CompareDocument(pair, startNotice), main: null);
        ToolWindow.FollowTheme(window, main: null);
        ToolWindow.Place(window, main: null, 1040, 600);
        s_open.Add(window);
        window.Activate();
    }

    /// <summary>
    /// For Exit: asks each Compare window with unsaved changes, in turn, whether to save them, and waits for the
    /// saves. False when the person cancelled or a save failed; then Exit stops and every window stays open.
    /// </summary>
    internal static async Task<bool> SettleAllChangesAsync()
    {
        foreach (var window in s_open.ToArray())
        {
            if (window._isClosed || !await window.Model.HasUnsavedChangesAsync())
                continue;
            window.Activate();
            if (!await window.SettleChangesAsync())
                return false;
        }
        return true;
    }

    /// <summary>Closes every Compare window, for Exit, after <see cref="SettleAllChangesAsync"/>; none of them activates the main window.</summary>
    internal static void CloseAll()
    {
        foreach (var window in s_open.ToArray())
        {
            window._activatesMain = false;
            window._mayClose = true;
            window.Close();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        MeasureLine();
        ResizeDocument();
        LeftDocument.Focus(FocusState.Programmatic);
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(this));
        _ = Work.ObserveAsync(Model.OpenAsync());
    }

    // A row of the page is one line of the text block, so the rows that fit and the place of each
    // row's mark follow from one line of the monospace font.
    private void MeasureLine()
    {
        var probe = new TextBlock { Style = LeftPage.Style, Text = "0" };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _lineHeight = Math.Ceiling(probe.DesiredSize.Height);
        LeftPage.LineHeight = _lineHeight;
        RightPage.LineHeight = _lineHeight;
    }

    private void ResizeDocument()
    {
        if (_lineHeight <= 0)
            return;
        var padding = LeftDocument.Padding;
        // The horizontal scroll bar takes the last row's place when a line is wider than the side.
        var height = LeftDocument.ActualHeight - padding.Top - padding.Bottom;
        Model.Resize((int)(height / _lineHeight));
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_isClosed)
            return;
        switch (args.PropertyName)
        {
            case nameof(CompareDocument.Page):
                // Rows that move under an open line would put the typed text in another row.
                EndEdit(commit: true);
                RenderPage();
                break;
            case nameof(CompareDocument.CaretPageRow):
            case nameof(CompareDocument.CaretSide):
                RenderCaret();
                break;
            case nameof(CompareDocument.Title):
                Title = Model.Title;
                break;
            case nameof(CompareDocument.LeftEncoding):
            case nameof(CompareDocument.RightEncoding):
                ShowEncodings();
                break;
            case nameof(CompareDocument.IsShown) when !Model.IsShown && Model.CanRetry:
                // The sides hide, and Windows would drop their focus; Retry takes it.
                RetryButton.Focus(FocusState.Programmatic);
                break;
            case nameof(CompareDocument.IsShown) when Model.IsShown && RetryButton.FocusState != FocusState.Unfocused:
                LeftDocument.Focus(FocusState.Programmatic);
                break;
        }
    }

    private void RenderPage()
    {
        var page = Model.Page;
        Render(LeftPage, LeftRows, page.Left, page.LeftMarks, page.LeftFound, page.DifferingRows, page.LeftChosen);
        Render(RightPage, RightRows, page.Right, page.RightMarks, page.RightFound, page.DifferingRows, page.RightChosen);
        RenderCaret();

        Scroller.IsEnabled = Model.CanScroll;
        Scroller.Minimum = 0;
        Scroller.Maximum = Model.MaxTop;
        Scroller.ViewportSize = Model.Rows;
        Scroller.LargeChange = Model.Rows;
        Scroller.SmallChange = 1;
        Scroller.Value = Math.Min(Model.Top, Model.MaxTop);
    }

    private void Render(TextBlock text, Grid rows, string page, IReadOnlyList<ViewerSpan> marks, IReadOnlyList<ViewerSpan> found,
        IReadOnlyList<int> differing, IReadOnlyList<int> chosen)
    {
        text.Text = page;
        // New highlighters each time, because the text block draws ranges when a highlighter is
        // added, and the brushes then follow a change of theme.
        text.TextHighlighters.Clear();
        AddHighlighter(marks, "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");
        // The found text shows as the Viewer shows it, as a selection.
        AddHighlighter(found, "TextControlSelectionHighlightColor", "TextOnAccentFillColorPrimaryBrush");

        // A text block colours characters, not a whole row, so a band behind the side marks each row that differs.
        rows.Children.Clear();
        var fill = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        var top = LeftDocument.Padding.Top;
        foreach (var row in differing)
        {
            rows.Children.Add(new Rectangle
            {
                Fill = fill,
                Height = _lineHeight,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, top + row * _lineHeight, 0, 0),
            });
        }
        // A dashed outline marks a line that Resync chose or paired; the caret's outline is solid.
        var stroke = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        foreach (var row in chosen)
        {
            rows.Children.Add(new Rectangle
            {
                Stroke = stroke,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 3, 2 },
                Height = _lineHeight,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, top + row * _lineHeight, 0, 0),
            });
        }

        void AddHighlighter(IReadOnlyList<ViewerSpan> spans, string background, string foreground)
        {
            if (spans.Count == 0)
                return;
            var highlighter = new TextHighlighter
            {
                Background = (Brush)Application.Current.Resources[background],
                Foreground = (Brush)Application.Current.Resources[foreground],
            };
            foreach (var span in spans)
                highlighter.Ranges.Add(new TextRange { StartIndex = span.Start, Length = span.Length });
            text.TextHighlighters.Add(highlighter);
        }
    }

    // The caret's row is outlined on both sides, as the prototype shows it; the side with the caret has the thicker line.
    private void RenderCaret()
    {
        var row = Model.CaretPageRow;
        var stroke = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        foreach (var (caret, side) in new[] { (_leftCaret, CompareSide.Left), (_rightCaret, CompareSide.Right) })
        {
            caret.Stroke = stroke;
            caret.Visibility = row >= 0 ? Visibility.Visible : Visibility.Collapsed;
            caret.Height = _lineHeight;
            caret.StrokeThickness = side == Model.CaretSide ? 2 : 1;
            caret.Margin = new Thickness(0, LeftDocument.Padding.Top + Math.Max(0, row) * _lineHeight, 0, 0);
        }
    }

    private static Rectangle NewCaret() => new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false,
    };

    // ApplyText names the items.
    private void BuildEncodingMenu(MenuFlyoutSubItem menu, CompareSide side)
    {
        foreach (var encoding in new[]
                 {
                     ViewerEncoding.Ansi, ViewerEncoding.Oem, ViewerEncoding.Utf8, ViewerEncoding.Utf16LittleEndian,
                     ViewerEncoding.Utf16BigEndian,
                 })
            AddEncoding(menu.Items, encoding);
        menu.Items.Add(new MenuFlyoutSeparator());
        var other = new MenuFlyoutSubItem();
        foreach (var page in ViewerEncodings.OtherCodePages)
            AddEncoding(other.Items, page.Encoding);
        menu.Items.Add(other);
        _otherCodePages.Add(other);

        void AddEncoding(IList<MenuFlyoutItemBase> items, ViewerEncoding encoding)
        {
            var item = new RadioMenuFlyoutItem
            {
                GroupName = $"{side}Encoding",
                Command = Model.ChooseEncoding(side, encoding),
            };
            items.Add(item);
            _encodingItems.Add((item, side, encoding));
        }
    }

    private void ShowEncodings()
    {
        foreach (var (item, side, encoding) in _encodingItems)
            item.IsChecked = (side == CompareSide.Left ? Model.LeftEncoding : Model.RightEncoding) == encoding;
        LeftEncodingMenu.Text = Model.LeftEncoding is { } left
            ? Strings.Format("compare", "left_encoding_named", ViewerDocument.NameOf(left))
            : Strings.Get("compare", "left_encoding");
        RightEncodingMenu.Text = Model.RightEncoding is { } right
            ? Strings.Format("compare", "right_encoding_named", ViewerDocument.NameOf(right))
            : Strings.Get("compare", "right_encoding");
    }

    private void AddKey(VirtualKey key, VirtualKeyModifiers modifiers, Action act)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            args.Handled = true;
            act();
        };
        Root.KeyboardAccelerators.Add(accelerator);
    }

    private void Copy(CompareSide source)
    {
        EndEdit(commit: true);
        Model.Copy(source);
    }

    // The window's keys, as in Total Commander's Compare. A text box keeps its own keys, except the ones that
    // close it or leave it.
    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_isClosed || IsDown(VirtualKey.Menu))
            return;
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        var inFind = ReferenceEquals(focused, FindBox);
        var inEditor = _editor is { } open && ReferenceEquals(focused, open.Box);
        var side = ReferenceEquals(focused, LeftDocument) ? CompareSide.Left
            : ReferenceEquals(focused, RightDocument) ? CompareSide.Right : (CompareSide?)null;
        var control = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);
        var repeat = args.KeyStatus.WasKeyDown;

        args.Handled = true;
        switch (args.Key)
        {
            // A held Esc closes one Compare window, not the ones behind it.
            case VirtualKey.Escape when !repeat:
                if (inEditor)
                    EndEdit(commit: false);
                else if (inFind)
                    HideFind();
                else
                    RequestClose();
                return;
            case VirtualKey.Escape:
                return;
            case VirtualKey.Enter when inEditor && !shift:
                EndEdit(commit: true);
                return;
            case VirtualKey.Enter when inFind:
                Find(forward: !shift);
                return;
            case VirtualKey.F3 when !control:
                Find(forward: !shift);
                return;
            case VirtualKey.F7 when !control && !shift && !inEditor:
            case VirtualKey.F when control && !shift:
                ShowFind();
                return;
            case VirtualKey.S when control && !shift:
                _ = Work.ObserveAsync(SaveChangesAsync());
                return;
            case VirtualKey.F6 when !control && !shift:
                EndEdit(commit: true);
                Model.ToggleEditing();
                return;
            case VirtualKey.U when control && !shift && !inEditor && !inFind:
                Model.Swap.Execute(null);
                return;
            case VirtualKey.Z when control && !shift && !inEditor && !inFind:
                Model.UndoChange();
                return;
            case VirtualKey.Y when control && !shift && !inEditor && !inFind:
                Model.Redo.Execute(null);
                return;
            case VirtualKey.R when control && !shift && !inEditor && !inFind:
                _ = Work.ObserveAsync(ResyncAsync());
                return;
        }
        args.Handled = side is { } current && !control && !shift && SideKey(args.Key, current);
    }

    private bool SideKey(VirtualKey key, CompareSide side)
    {
        switch (key)
        {
            case VirtualKey.Up:
                Model.MoveCaret(-1);
                return true;
            case VirtualKey.Down:
                Model.MoveCaret(1);
                return true;
            case VirtualKey.PageUp:
                Model.MoveCaret(-Math.Max(1, Model.Rows - 1));
                return true;
            case VirtualKey.PageDown:
                Model.MoveCaret(Math.Max(1, Model.Rows - 1));
                return true;
            case VirtualKey.Home:
                Model.MoveCaretToStart();
                return true;
            case VirtualKey.End:
                Model.MoveCaretToEnd();
                return true;
            case VirtualKey.Enter:
            case VirtualKey.F2:
                Model.FocusSide(side);
                BeginEdit();
                return true;
            default:
                return false;
        }
    }

    // Typing in a side in edit mode opens its caret's line with the typed character at its end.
    private void OnCharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        if (_editor is not null || char.IsControl(args.Character) || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu))
            return;
        if (!Model.IsEditing && !Model.IsHex)
            return;
        args.Handled = true;
        BeginEdit(args.Character.ToString());
    }

    private void OnPressed(CompareSide side, PointerRoutedEventArgs args)
    {
        if (_lineHeight <= 0)
            return;
        var page = side == CompareSide.Left ? LeftPage : RightPage;
        var y = args.GetCurrentPoint(page).Position.Y;
        if (y >= 0)
            Model.PlaceCaret(side, (int)(y / _lineHeight));
        (side == CompareSide.Left ? LeftDocument : RightDocument).Focus(FocusState.Pointer);
    }

    /// <summary>Opens the caret's line in a box over its row; Enter puts the text in, Shift+Enter starts a new line.</summary>
    private void BeginEdit(string? typed = null)
    {
        if (_editor is not null || Model.BeginEdit() is not { } edit)
            return;
        var page = edit.Side == CompareSide.Left ? LeftPage : RightPage;
        var box = new TextBox
        {
            Text = edit.Text + typed,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            IsSpellCheckEnabled = false,
            FontFamily = page.FontFamily,
            FontSize = page.FontSize,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, Math.Max(0, LeftDocument.Padding.Top + edit.PageRow * _lineHeight - 6), 4, 0),
        };
        NameEditor(edit.Side, box);
        box.LostFocus += (_, _) => EndEdit(commit: true);
        (edit.Side == CompareSide.Left ? LeftSide : RightSide).Children.Add(box);
        _editor = (edit, box);
        box.Focus(FocusState.Programmatic);
        box.Select(box.Text.Length, 0);
    }

    private static void NameEditor(CompareSide side, TextBox box)
    {
        AutomationProperties.SetName(box, side == CompareSide.Left
            ? Strings.Get("compare", "line_left")
            : Strings.Get("compare", "line_right"));
        ToolTipService.SetToolTip(box, Strings.Get("compare", "line_tip"));
    }

    private void EndEdit(bool commit)
    {
        if (_editor is not { } open)
            return;
        var (edit, box) = open;
        _editor = null;
        var document = edit.Side == CompareSide.Left ? LeftDocument : RightDocument;
        // Focus moves first, because Windows drops the focus of a control that leaves the tree.
        if (box.FocusState != FocusState.Unfocused)
            document.Focus(FocusState.Programmatic);
        (edit.Side == CompareSide.Left ? LeftSide : RightSide).Children.Remove(box);
        if (commit)
            _ = Work.ObserveAsync(Model.CommitEditAsync(edit, box.Text));
    }

    /// <summary>Waits for the line that was being typed, so Resync chooses a line of the text that then shows.</summary>
    private async Task ResyncAsync()
    {
        EndEdit(commit: true);
        await Model.HasUnsavedChangesAsync();
        Model.Resync();
    }

    private void ShowFind()
    {
        EndEdit(commit: true);
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
    }

    private void HideFind()
    {
        // Focus moves first, because Windows drops the focus of a control that hides.
        (Model.CaretSide == CompareSide.Left ? LeftDocument : RightDocument).Focus(FocusState.Programmatic);
        FindBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>Finds the next or previous match; with nothing to look for yet, opens Find.</summary>
    private void Find(bool forward)
    {
        if (!Model.HasFindQuery)
        {
            ShowFind();
            return;
        }
        (forward ? Model.FindNext : Model.FindPrevious).Execute(null);
    }

    /// <summary>Ctrl+S: saves each changed side to its own file, once the edits typed before it are in.</summary>
    private async Task<bool> SaveChangesAsync()
    {
        EndEdit(commit: true);
        await Model.HasUnsavedChangesAsync();
        return await ResolveAsync(await Model.SaveChangesAsync());
    }

    private async Task<bool> SaveSideAsync(CompareSide side)
    {
        EndEdit(commit: true);
        await Model.HasUnsavedChangesAsync();
        var original = new ComparisonSaveTarget.Original();
        return await ResolveAsync(await Model.SaveAsync(side == CompareSide.Left ? original : null,
            side == CompareSide.Right ? original : null));
    }

    private async Task<bool> SaveSideAsAsync(CompareSide side)
    {
        EndEdit(commit: true);
        var path = Model.PathOf(side);
        var picker = new FileSavePicker(AppWindow.Id)
        {
            SuggestedFileName = System.IO.Path.GetFileName(path),
            SuggestedFolder = System.IO.Path.GetDirectoryName(path) ?? string.Empty,
        };
        var picked = await picker.PickSaveFileAsync();
        if (picked is null || _isClosed)
            return false;
        await Model.HasUnsavedChangesAsync();
        // The picker already asked whether to replace a file that has the chosen name.
        var target = new ComparisonSaveTarget.NewFile(picked.Path) { ReplacesExisting = true };
        return await ResolveAsync(await Model.SaveAsync(side == CompareSide.Left ? target : null,
            side == CompareSide.Right ? target : null));
    }

    /// <summary>
    /// A side that another program changed after Compare read it is never written over; the person chooses
    /// whether its changes go to another file.
    /// </summary>
    /// <returns>Whether every requested side ended saved.</returns>
    private async Task<bool> ResolveAsync(CompareSaveResult result)
    {
        var saved = result.IsSaved;
        foreach (var side in result.ChangedOnDisk)
            saved &= !_isClosed && await _dialogs.AskSaveChangedFileAsync(Model.PathOf(side)) && await SaveSideAsAsync(side);
        return saved;
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_mayClose)
            return;
        args.Cancel = true;
        RequestClose();
    }

    private void RequestClose()
    {
        if (!_isAskingClose && !_isClosed)
            _ = Work.ObserveAsync(CloseAfterQuestionAsync());
    }

    private async Task CloseAfterQuestionAsync()
    {
        _isAskingClose = true;
        bool settled;
        try
        {
            settled = await SettleChangesAsync();
        }
        finally
        {
            _isAskingClose = false;
        }
        if (!settled || _isClosed)
            return;
        _mayClose = true;
        Close();
    }

    /// <summary>
    /// Asks once whether to save the unsaved changes: Save, Don't save or Cancel, with Cancel the default because
    /// the person asked to close. True when the window may close.
    /// </summary>
    private async Task<bool> SettleChangesAsync()
    {
        EndEdit(commit: true);
        if (!await Model.HasUnsavedChangesAsync())
            return true;
        return await _dialogs.AskSaveChangesAsync(Model.ChangedNames) switch
        {
            SaveChoice.Save => await SaveChangesAsync(),
            SaveChoice.DontSave => true,
            _ => false
        };
    }

    private void OnScroll(object sender, ScrollEventArgs args)
    {
        switch (args.ScrollEventType)
        {
            case ScrollEventType.SmallDecrement:
                Model.ScrollRows(-1);
                break;
            case ScrollEventType.SmallIncrement:
                Model.ScrollRows(1);
                break;
            case ScrollEventType.LargeDecrement:
                Model.ScrollPages(-1);
                break;
            case ScrollEventType.LargeIncrement:
                Model.ScrollPages(1);
                break;
            case ScrollEventType.First:
                Model.ScrollTo(0);
                break;
            case ScrollEventType.Last:
                Model.ScrollTo(Model.MaxTop);
                break;
            case ScrollEventType.ThumbTrack:
            case ScrollEventType.ThumbPosition:
                Model.ScrollTo((long)Math.Round(args.NewValue));
                break;
        }
    }

    private void OnWheel(object sender, PointerRoutedEventArgs args)
    {
        var properties = args.GetCurrentPoint((UIElement)sender).Properties;
        if (properties.IsHorizontalMouseWheel || IsDown(VirtualKey.Control))
            return;
        args.Handled = true;
        // A precision touchpad sends small steps, so they add up to whole rows.
        _wheel += properties.MouseWheelDelta;
        var rows = _wheel / WheelPerRow;
        _wheel -= rows * WheelPerRow;
        Model.ScrollRows(-rows);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        s_open.Remove(this);
        AppWindow.Closing -= OnClosing;
        Strings.Changed -= ApplyText;
        Model.PropertyChanged -= OnModelChanged;
        _dialogs.Close();
        _ = Work.ObserveAsync(Model.CloseAsync());
        // Windows would otherwise activate whichever window was behind this one. A main window
        // that the person minimized or hid stays so.
        if (_main is null || !_activatesMain)
            return;
        var main = _main.AppWindow;
        if (main.IsVisible && main.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            _main.Activate();
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
