using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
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
/// has no main window, and its process ends when it closes.
/// </summary>
public sealed partial class CompareWindow : Window
{
    // Windows scrolls 3 rows for each 120 units of the wheel.
    private const int WheelPerRow = 40;

    private static readonly List<CompareWindow> s_open = [];

    private readonly Window? _main;
    private double _lineHeight;
    private int _wheel;
    private bool _activatesMain = true;
    private bool _isClosed;

    private CompareWindow(CompareDocument model, Window? main)
    {
        _main = main;
        Model = model;
        InitializeComponent();
        Title = Model.Title;

        Model.PropertyChanged += OnModelChanged;
        Root.Loaded += OnLoaded;
        Root.PreviewKeyDown += OnKeyDown;
        LeftDocument.SizeChanged += (_, _) => ResizeDocument();
        // The scroll viewers handle the wheel for panning, so their handled events are observed too.
        LeftDocument.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        RightDocument.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        Scroller.Scroll += OnScroll;
        AddKey(VirtualKey.Down, VirtualKeyModifiers.Menu, () => Model.Next.Execute(null));
        AddKey(VirtualKey.Up, VirtualKeyModifiers.Menu, () => Model.Previous.Execute(null));
        Closed += OnClosed;
    }

    internal CompareDocument Model { get; }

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

    /// <summary>Closes every Compare window, for Exit; none of them activates the main window.</summary>
    internal static void CloseAll()
    {
        foreach (var window in s_open.ToArray())
        {
            window._activatesMain = false;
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
                RenderPage();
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
        Render(LeftPage, LeftRows, page.Left, page.LeftMarks, page.DifferingRows);
        Render(RightPage, RightRows, page.Right, page.RightMarks, page.DifferingRows);

        Scroller.IsEnabled = Model.CanScroll;
        Scroller.Minimum = 0;
        Scroller.Maximum = Model.MaxTop;
        Scroller.ViewportSize = Model.Rows;
        Scroller.LargeChange = Model.Rows;
        Scroller.SmallChange = 1;
        Scroller.Value = Math.Min(Model.Top, Model.MaxTop);
    }

    private void Render(TextBlock text, Grid rows, string page, IReadOnlyList<ViewerSpan> marks, IReadOnlyList<int> differing)
    {
        text.Text = page;
        // A new highlighter each time, because the text block draws ranges when a highlighter is
        // added, and the brushes then follow a change of theme.
        text.TextHighlighters.Clear();
        if (marks.Count > 0)
        {
            var highlighter = new TextHighlighter
            {
                Background = (Brush)Application.Current.Resources["SystemFillColorCriticalBackgroundBrush"],
                Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            };
            foreach (var mark in marks)
                highlighter.Ranges.Add(new TextRange { StartIndex = mark.Start, Length = mark.Length });
            text.TextHighlighters.Add(highlighter);
        }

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

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_isClosed || IsDown(VirtualKey.Menu))
            return;
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        var onSide = ReferenceEquals(focused, LeftDocument) || ReferenceEquals(focused, RightDocument);
        var control = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);

        // A held Esc closes one Compare window, not the ones behind it.
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown)
                Close();
            return;
        }
        if (!onSide || shift)
            return;
        args.Handled = args.Key switch
        {
            VirtualKey.Up when !control => Act(() => Model.ScrollRows(-1)),
            VirtualKey.Down when !control => Act(() => Model.ScrollRows(1)),
            VirtualKey.PageUp when !control => Act(() => Model.ScrollPages(-1)),
            VirtualKey.PageDown when !control => Act(() => Model.ScrollPages(1)),
            VirtualKey.Home => Act(() => Model.ScrollTo(0)),
            VirtualKey.End => Act(() => Model.ScrollTo(Model.MaxTop)),
            _ => false
        };

        static bool Act(Action act)
        {
            act();
            return true;
        }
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
        Model.PropertyChanged -= OnModelChanged;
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
