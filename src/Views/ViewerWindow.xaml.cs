using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Kit.Controls;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WindowPlacement = Syno.SyCo.Models.WindowPlacement;

namespace Syno.SyCo.Views;

/// <summary>
/// The Viewer: one file as Text, Hex or a picture, in a top-level window that no window owns, as Total
/// Commander's Lister is, so it has its own taskbar button. Its keys are its own. Closing it
/// activates the main window, so F3, Esc, Down, F3 walks through a folder's files.
/// </summary>
public sealed partial class ViewerWindow : Window
{
    // The scroll bar's range stands for the file's length, so its value is a fraction of the file.
    private const double ScrollRange = 1_000_000;
    // Windows scrolls 3 rows for each 120 units of the wheel.
    private const int WheelPerRow = 40;
    private const double MinFontSize = 8;
    private const double MaxFontSize = 40;
    private const double PictureZoomStep = 1.25;
    private const float MinPictureZoom = 0.01f;
    private const float MaxPictureZoom = 10;
    // A PDF's page is rendered again at the window's new size once a resize has rested this long.
    private static readonly TimeSpan ResizeRest = TimeSpan.FromMilliseconds(150);
    // The plus and minus keys of the main keyboard, which VirtualKey does not name.
    private const VirtualKey PlusKey = (VirtualKey)187;
    private const VirtualKey MinusKey = (VirtualKey)189;

    private static readonly List<ViewerWindow> s_open = [];

    private readonly Window _main;
    private readonly List<(RadioMenuFlyoutItem Item, ViewerEncoding Encoding)> _encodingItems = [];
    private readonly MenuFlyoutSubItem _otherCodePages = new();
    private double _cellWidth;
    private double _lineHeight;
    private double _defaultFontSize;
    private int _wheel;
    private int _zoomWheel;
    private (int Row, int Column)? _dragCell;
    private bool _activatesMain = true;
    private bool _sawF3Released;
    private bool _isClosed;
    private WindowPlacement? _restoredPlacement;
    private bool _maximized;
    private ViewerPicture? _shownPicture;
    // Cancels the render of the PDF page that shows when another page, size or file replaces it.
    private CancellationTokenSource? _pageRender;
    private bool _fitsWindow = true;
    // The zoom that fits the picture, and whether the scroll viewer has yet to report it.
    private double _fitZoom;
    private bool _isFitting;

    private ViewerWindow(ImmutableArray<string> files, int index, Window main, ViewedArchive? archive)
    {
        _main = main;
        Model = new ViewerDocument(files, index, PutOnClipboardAsync, archive);
        InitializeComponent();
        Title = Model.Title;
        BuildEncodingMenu();
        ApplyText();
        Strings.Changed += ApplyText;

        Model.PropertyChanged += OnModelChanged;
        // A theme or High Contrast change gives the swatches new brushes, which the page then takes.
        foreach (var swatch in new[] { FoundSwatch, FoundTextSwatch })
            swatch.RegisterPropertyChangedCallback(Border.BackgroundProperty, (_, _) => RenderPage());
        Root.Loaded += OnLoaded;
        Root.PreviewKeyDown += OnKeyDown;
        Root.KeyUp += (_, args) => _sawF3Released |= args.Key == VirtualKey.F3;
        Document.SizeChanged += (_, _) => ResizeDocument();
        // The scroll viewer handles pointer input for panning, so its handled events are observed too.
        Document.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Document.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        Document.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        Document.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        Document.PointerCaptureLost += (_, _) => _dragCell = null;
        Scroller.Scroll += OnScroll;
        PictureArea.SizeChanged += (_, _) => ResizePicture();
        PictureArea.ViewChanged += OnPictureViewChanged;
        PictureArea.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => PictureArea.Focus(FocusState.Pointer)), true);
        FitItem.Click += (_, _) => SetFit(!_fitsWindow);

        CloseItem.Click += (_, _) => Close();
        ZoomInItem.Click += (_, _) => Zoom(1);
        ZoomOutItem.Click += (_, _) => Zoom(-1);
        ZoomResetItem.Click += (_, _) => Zoom(0);
        FindItem.Click += (_, _) => ShowFind();
        FindNextItem.Click += (_, _) => Find(forward: true);
        FindPreviousItem.Click += (_, _) => Find(forward: false);
        FindNextButton.Click += (_, _) => Find(forward: true);
        FindPreviousButton.Click += (_, _) => Find(forward: false);
        CloseFindButton.Click += (_, _) => HideFind();
        GoToItem.Click += (_, _) => ShowGoTo();
        CloseGoToButton.Click += (_, _) => HideGoTo();
        Closed += OnClosed;
    }

    internal ViewerDocument Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>
    /// Sets the captions that code builds: the tooltips and menu items with a key name, the encoding menu's code pages,
    /// Go to's hint and the document's text. The XAML's fixed captions follow the language through their bindings.
    /// </summary>
    private void ApplyText()
    {
        var escape = Strings.ShortcutText(VirtualKey.Escape);
        ToolTipService.SetToolTip(FindPreviousButton, Strings.WithShortcut(Strings.Get("viewer", "find_previous"),
            Strings.ShortcutText(VirtualKey.F3, VirtualKeyModifiers.Shift)));
        ToolTipService.SetToolTip(FindNextButton, Strings.WithShortcut(Strings.Get("viewer", "find_next"),
            Strings.Format("keys", "or", Strings.ShortcutText(VirtualKey.F3), Strings.ShortcutText(VirtualKey.Enter))));
        ToolTipService.SetToolTip(CloseFindButton, Strings.WithShortcut(Strings.Get("viewer", "close_find"), escape));
        ToolTipService.SetToolTip(CloseGoToButton, Strings.WithShortcut(Strings.Get("viewer", "close_go_to"), escape));
        ToolTipService.SetToolTip(RetryButton, Strings.WithShortcut(Strings.Get("viewer", "retry_tip"),
            Strings.ShortcutText(VirtualKey.F2)));
        ToolTipService.SetToolTip(ShowTextButton, Strings.WithShortcut(Strings.Get("viewer", "show_text_tip"),
            Strings.ShortcutText(VirtualKey.Number1)));
        ToolTipService.SetToolTip(ShowHexButton, Strings.WithShortcut(Strings.Get("viewer", "show_hex_tip"),
            Strings.ShortcutText(VirtualKey.Number3)));
        CloseItem.KeyboardAcceleratorTextOverride = escape;
        CopyItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.C, VirtualKeyModifiers.Control);
        SelectAllItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.A, VirtualKeyModifiers.Control);
        FindPreviousItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.F3, VirtualKeyModifiers.Shift);
        GoToItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.G, VirtualKeyModifiers.Control);
        ZoomInItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.Add, VirtualKeyModifiers.Control);
        ZoomOutItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.Subtract, VirtualKeyModifiers.Control);
        ZoomResetItem.KeyboardAcceleratorTextOverride = Strings.ShortcutText(VirtualKey.Number0, VirtualKeyModifiers.Control);
        _otherCodePages.Text = Strings.Get("viewer", "other_code_pages");
        foreach (var (item, encoding) in _encodingItems)
            item.Text = EncodingText(encoding);
        ShowGoToHint();
        Model.RefreshText();
    }

    /// <summary>
    /// Where the last Viewer that closed was, in its restored size, and whether it was maximized. The first Viewer
    /// opens there while it lies on a screen; the main window loads and saves it with the view state.
    /// </summary>
    internal static WindowPlacement? Placement { get; set; }

    /// <summary>Opens a new Viewer of the file at the index in the files, below and to the right of the last one, so the
    /// two never cover each other exactly. Next file and Previous file show the others.</summary>
    /// <param name="main">The window that activates when this Viewer closes.</param>
    /// <param name="archive">For files inside an archive: the Viewer writes each one out when it shows it, with the progress.</param>
    internal static ViewerWindow Open(ImmutableArray<string> files, int index, Window main, ViewedArchive? archive = null)
    {
        var window = new ViewerWindow(files, index, main, archive);
        ToolWindow.FollowTheme(window, main);
        if (s_open.Count == 0 && Placement?.FitIn(WorkAreas()) is { } saved)
        {
            window.AppWindow.MoveAndResize(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height));
            window.RememberPlacement();
            if (saved.Maximized && window.AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.Maximize();
        }
        else if (s_open.Count == 0)
            ToolWindow.Place(window, main, 1000, 700);
        else
        {
            var last = s_open[^1].AppWindow;
            var step = last.TitleBar.Height > 0 ? last.TitleBar.Height : 32;
            window.AppWindow.MoveAndResize(new RectInt32(last.Position.X + step, last.Position.Y + step,
                last.Size.Width, last.Size.Height));
        }
        window.RememberPlacement();
        window.AppWindow.Changed += (_, change) =>
        {
            if (change.DidPositionChange || change.DidSizeChange || change.DidPresenterChange)
                window.RememberPlacement();
        };
        s_open.Add(window);
        window.Activate();
        return window;
    }

    // Each screen's work area in screen pixels; Windows gives a work area within its screen's bounds.
    private static List<(int X, int Y, int Width, int Height)> WorkAreas()
    {
        var displays = DisplayArea.FindAll();
        var areas = new List<(int X, int Y, int Width, int Height)>(displays.Count);
        for (var index = 0; index < displays.Count; index++)
        {
            var work = displays[index].WorkArea;
            areas.Add((work.X, work.Y, work.Width, work.Height));
        }
        return areas;
    }

    // A minimized Viewer keeps the place it had; a maximized one keeps its restored size for the next start.
    private void RememberPlacement()
    {
        if (_isClosed || AppWindow.Presenter is not OverlappedPresenter presenter ||
            presenter.State == OverlappedPresenterState.Minimized)
            return;
        if (presenter.State == OverlappedPresenterState.Restored)
            _restoredPlacement = new WindowPlacement
            {
                X = AppWindow.Position.X, Y = AppWindow.Position.Y,
                Width = AppWindow.Size.Width, Height = AppWindow.Size.Height,
            };
        _maximized = presenter.State == OverlappedPresenterState.Maximized;
    }

    /// <summary>Closes every Viewer, for Exit; none of them activates the main window.</summary>
    internal static void CloseAll()
    {
        foreach (var window in s_open.ToArray())
        {
            window._activatesMain = false;
            window.Close();
        }
    }

    public static Visibility VisibleUnless(bool shown) => shown ? Visibility.Collapsed : Visibility.Visible;

    public static string NoticeGlyph(ViewerNoticeKind kind) => kind switch
    {
        ViewerNoticeKind.Warning => Segoe.TriangleAlert,
        ViewerNoticeKind.Error => Segoe.CircleX,
        _ => string.Empty
    };

    public static Tone NoticeTone(ViewerNoticeKind kind) => kind == ViewerNoticeKind.Error ? Tone.Critical : Tone.Caution;

    public static string NoticeName(ViewerNoticeKind kind) => kind switch
    {
        ViewerNoticeKind.Warning => Strings.Get("viewer", "warning"),
        ViewerNoticeKind.Error => Strings.Get("viewer", "error"),
        _ => string.Empty
    };

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        _defaultFontSize = Page.FontSize;
        MeasureCell();
        ResizeDocument();
        UpdateScrolling();
        Document.Focus(FocusState.Programmatic);
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(this));
        _ = Work.ObserveAsync(Model.OpenAsync());
    }

    // Rows and columns follow from one cell of the monospace font, so a row of the page is one
    // line of the text block and a cell is found from a point without asking the layout.
    private void MeasureCell()
    {
        const int sample = 64;
        var probe = new TextBlock { Style = Page.Style, FontSize = Page.FontSize, Text = new string('0', sample) };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _cellWidth = probe.DesiredSize.Width / sample;
        _lineHeight = Math.Ceiling(probe.DesiredSize.Height);
        Page.LineHeight = _lineHeight;
    }

    private void ResizeDocument()
    {
        if (_lineHeight <= 0 || _cellWidth <= 0)
            return;
        var padding = Document.Padding;
        var height = Document.ActualHeight - padding.Top - padding.Bottom;
        var width = Document.ActualWidth - padding.Left - padding.Right;
        Model.Resize((int)(height / _lineHeight), (int)(width / _cellWidth));
    }

    /// <summary>Makes the page's font one point larger or smaller, or the default size for 0, as Lister's Ctrl+0; a
    /// picture zooms by a quarter, or fits the window for 0.</summary>
    private void Zoom(int step)
    {
        if (Model.IsPicture)
        {
            ZoomPicture(step);
            return;
        }
        if (_defaultFontSize <= 0)
            return;
        var size = step == 0 ? _defaultFontSize : Math.Clamp(Page.FontSize + step, MinFontSize, MaxFontSize);
        if (size == Page.FontSize)
            return;
        Page.FontSize = size;
        MeasureCell();
        ResizeDocument();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_isClosed)
            return;
        switch (args.PropertyName)
        {
            case nameof(ViewerDocument.PageText):
                RenderPage();
                break;
            case nameof(ViewerDocument.Title):
                Title = Model.Title;
                break;
            case nameof(ViewerDocument.Wrap):
            case nameof(ViewerDocument.IsHex):
                UpdateScrolling();
                break;
            case nameof(ViewerDocument.EncodingName):
                foreach (var (item, encoding) in _encodingItems)
                    item.IsChecked = Model.IsText && encoding == Model.Encoding;
                break;
            case nameof(ViewerDocument.Picture):
                PresentPicture();
                break;
        }
    }

    private void PresentPicture()
    {
        var picture = Model.Picture;
        // Another page of the same PDF keeps the shown one until it is rendered, so stepping does not flash.
        var samePdf = _shownPicture is ViewerPicture.Pages before && picture is ViewerPicture.Pages after &&
            ReferenceEquals(before.Document, after.Document);
        var samePicture = picture is not null && ReferenceEquals(picture, _shownPicture);
        _shownPicture = picture;
        if (!samePdf)
            KeepContentFocus();
        if (samePicture)
            return;

        _pageRender?.Cancel();
        _pageRender = null;
        if (!samePdf)
            Picture.Source = null;
        // Find and Go to work on a page of Text or Hex, and a PDF's page always fits the window.
        var isPicture = picture is not null;
        FindItem.IsEnabled = FindNextItem.IsEnabled = FindPreviousItem.IsEnabled = GoToItem.IsEnabled = !isPicture;
        ZoomInItem.IsEnabled = ZoomOutItem.IsEnabled = ZoomResetItem.IsEnabled = !isPicture || picture is ViewerPicture.Image;
        if (isPicture)
            FindBar.Visibility = GoToBar.Visibility = Visibility.Collapsed;
        switch (picture)
        {
            case ViewerPicture.Image image:
                ArrangePicture(scrolls: true);
                _ = Work.ObserveAsync(ShowImageAsync(image));
                break;
            case ViewerPicture.Pages pages:
                if (!samePdf)
                    ArrangePicture(scrolls: false);
                RenderPdfPage(pages, TimeSpan.Zero);
                break;
        }
    }

    // A picture has its own size and scrolls. A PDF's page is as large as the window allows and does not zoom.
    private void ArrangePicture(bool scrolls)
    {
        PictureArea.MinZoomFactor = scrolls ? MinPictureZoom : 1;
        PictureArea.MaxZoomFactor = scrolls ? MaxPictureZoom : 1;
        PictureArea.HorizontalScrollMode = PictureArea.VerticalScrollMode = scrolls ? ScrollMode.Auto : ScrollMode.Disabled;
        PictureArea.HorizontalScrollBarVisibility = PictureArea.VerticalScrollBarVisibility =
            scrolls ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        Picture.Stretch = scrolls ? Stretch.Fill : Stretch.Uniform;
        Picture.Width = Picture.Height = double.NaN;
    }

    private bool IsWanted(ViewerPicture picture) => !_isClosed && ReferenceEquals(Model.Picture, picture);

    /// <summary>Decodes the picture without the window's thread waiting, and drops a decode that ends late.</summary>
    private async Task ShowImageAsync(ViewerPicture.Image image)
    {
        var result = await Model.ReadPictureAsync(() => PictureDecoding.DecodeWholeAsync(image.Path, () => IsWanted(image)));
        if (!IsWanted(image))
            return;
        switch (result)
        {
            case PictureDecode.Failed failed:
                Model.ReportPictureFailure(image, failed.Reason, failed.DecodeError);
                break;
            case PictureDecode.Decoded decoded:
                // One pixel of the picture is one pixel of the screen at zoom 1, also when the decode was bounded.
                var scale = Root.XamlRoot.RasterizationScale;
                Picture.Width = decoded.Width / scale;
                Picture.Height = decoded.Height / scale;
                Picture.Source = decoded.Bitmap;
                PictureArea.UpdateLayout();
                Model.ShowPixels(image, decoded.Width, decoded.Height);
                SetFit(_fitsWindow);
                break;
        }
    }

    private void RenderPdfPage(ViewerPicture.Pages pages, TimeSpan rest)
    {
        // Not disposed: the render may still read its token, and a source without a timer holds nothing.
        _pageRender?.Cancel();
        _pageRender = new CancellationTokenSource();
        _ = Work.ObserveAsync(ShowPdfPageAsync(pages, rest, _pageRender.Token));
    }

    /// <summary>Renders the PDF page off the window's thread to fit the window in physical pixels, then shows it unless
    /// another page, size or file replaced it.</summary>
    private async Task ShowPdfPageAsync(ViewerPicture.Pages pages, TimeSpan rest, CancellationToken token)
    {
        try
        {
            if (rest > TimeSpan.Zero)
                await Task.Delay(rest, token);
            var scale = Root.XamlRoot.RasterizationScale;
            var (width, height) = (ContentArea.ActualWidth * scale, ContentArea.ActualHeight * scale);
            var png = await Model.ReadPictureAsync(() =>
                Task.Run(() => pages.Document.RenderAsync(pages.Index, width, height, token), token));
            if (png is null || token.IsCancellationRequested || !IsWanted(pages))
                return;
            var bitmap = await PictureDecoding.FromPngAsync(png);
            if (token.IsCancellationRequested || !IsWanted(pages))
                return;
            Picture.Source = bitmap;
            // The picture shown before can have left its own zoom.
            PictureArea.ChangeView(0, 0, 1, disableAnimation: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is COMException or IOException or ArgumentException)
        {
            if (!_isClosed)
                Model.ReportPageFailure(pages, ViewerDocument.Describe(error));
        }
    }

    private void ResizePicture()
    {
        if (_isClosed)
            return;
        if (Model.Picture is ViewerPicture.Pages pages && Picture.Source is not null)
            RenderPdfPage(pages, ResizeRest);
        else if (_fitsWindow)
            FitPicture();
    }

    /// <summary>Fits the picture to the window, or shows it at its actual size, as Lister's F. The next pictures follow.</summary>
    private void SetFit(bool fits)
    {
        KeepFit(fits);
        if (fits)
            FitPicture();
        else
            ShowAtZoom(1, 0, 0);
    }

    private void KeepFit(bool fits)
    {
        _fitsWindow = fits;
        _isFitting = false;
        FitItem.IsChecked = fits;
    }

    // A picture smaller than the window keeps its actual size, because enlarging an icon only blurs it.
    private void FitPicture()
    {
        if (Picture.Source is null || !Model.ShowsImage || Picture.Width is not > 0 || Picture.Height is not > 0)
            return;
        _fitZoom = Math.Clamp(Math.Min(PictureArea.ActualWidth / Picture.Width, PictureArea.ActualHeight / Picture.Height),
            PictureArea.MinZoomFactor, 1);
        _isFitting = ShowAtZoom(_fitZoom, 0, 0);
    }

    private void ZoomPicture(int step)
    {
        if (Picture.Source is null || !Model.ShowsImage)
            return;
        if (step == 0)
        {
            SetFit(true);
            return;
        }
        var before = PictureArea.ZoomFactor;
        var zoom = Math.Clamp(before * Math.Pow(PictureZoomStep, step), PictureArea.MinZoomFactor, PictureArea.MaxZoomFactor);
        KeepFit(false);
        // The point in the middle of the window stays there.
        var grown = zoom / before;
        var (middleX, middleY) = (PictureArea.ViewportWidth / 2, PictureArea.ViewportHeight / 2);
        ShowAtZoom(zoom, (PictureArea.HorizontalOffset + middleX) * grown - middleX,
            (PictureArea.VerticalOffset + middleY) * grown - middleY);
    }

    /// <returns>True when the scroll viewer has yet to report the change.</returns>
    private bool ShowAtZoom(double zoom, double left, double top)
    {
        var changes = PictureArea.ChangeView(Math.Max(0, left), Math.Max(0, top), (float)zoom, disableAnimation: true);
        Model.ShowZoom(zoom);
        return changes;
    }

    // Ctrl+wheel and a pinch zoom inside the scroll viewer, so a zoom that is not the fitted one is the person's own.
    private void OnPictureViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_isClosed || Picture.Source is null || !Model.ShowsImage)
            return;
        var isFit = Math.Abs(PictureArea.ZoomFactor - _fitZoom) < 0.001;
        if (isFit)
            _isFitting = false;
        else if (_isFitting)
            return;
        Model.ShowZoom(PictureArea.ZoomFactor);
        if (_fitsWindow && !isFit)
            KeepFit(false);
    }

    /// <summary>Moves the keyboard from content that hides to the content that takes its place, after its bindings have
    /// shown it. The Find and Go to boxes keep the keyboard.</summary>
    private void KeepContentFocus()
    {
        if (Root.XamlRoot is null)
            return;
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        if (!Model.IsPicture && (ReferenceEquals(focused, FindBox) || ReferenceEquals(focused, GoToBox)))
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
                return;
            Control? content = Model.ShowsPage ? Document : Model.ShowsPicture ? PictureArea
                : Model.IsPictureFailed ? ShowTextButton : Model.CanRetry ? RetryButton : null;
            if (content is { FocusState: FocusState.Unfocused })
                content.Focus(FocusState.Programmatic);
        });
    }

    private void RenderPage()
    {
        Page.Text = Model.PageText;
        // A new highlighter each time, because the text block draws ranges when a highlighter is added.
        Page.TextHighlighters.Clear();
        if (Model.Highlights.Count > 0)
        {
            var highlighter = new TextHighlighter { Background = FoundSwatch.Background, Foreground = FoundTextSwatch.Background };
            foreach (var span in Model.Highlights)
                highlighter.Ranges.Add(new TextRange { StartIndex = span.Start, Length = span.Length });
            Page.TextHighlighters.Add(highlighter);
        }

        var viewport = Math.Clamp(Model.ScrollViewport, 0, 1) * ScrollRange;
        Scroller.Minimum = 0;
        Scroller.Maximum = Math.Max(0, ScrollRange - viewport);
        Scroller.ViewportSize = viewport;
        Scroller.LargeChange = viewport;
        Scroller.Value = Math.Min(Model.ScrollValue * ScrollRange, Scroller.Maximum);
    }

    // Long lines scroll sideways while wrapping is off; a hex row is wider than a narrow window.
    private void UpdateScrolling()
    {
        var sideways = !Model.Wrap || Model.IsHex;
        Document.HorizontalScrollMode = sideways ? ScrollMode.Enabled : ScrollMode.Disabled;
        Document.HorizontalScrollBarVisibility = sideways ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        if (!sideways)
            Document.ChangeView(0, null, null, disableAnimation: true);
    }

    // ApplyText names the items.
    private void BuildEncodingMenu()
    {
        AddEncoding(EncodingMenu.Items, ViewerEncoding.Ansi, "A");
        AddEncoding(EncodingMenu.Items, ViewerEncoding.Oem, "S");
        AddEncoding(EncodingMenu.Items, ViewerEncoding.Utf8, "7");
        AddEncoding(EncodingMenu.Items, ViewerEncoding.Utf16LittleEndian, "6");
        AddEncoding(EncodingMenu.Items, ViewerEncoding.Utf16BigEndian, string.Empty);
        EncodingMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var page in ViewerEncodings.OtherCodePages)
            AddEncoding(_otherCodePages.Items, page.Encoding, string.Empty);
        EncodingMenu.Items.Add(_otherCodePages);
    }

    private void AddEncoding(IList<MenuFlyoutItemBase> items, ViewerEncoding encoding, string key)
    {
        var item = new RadioMenuFlyoutItem
        {
            GroupName = "Encoding",
            Command = Model.ChooseEncoding(encoding),
            KeyboardAcceleratorTextOverride = key,
        };
        items.Add(item);
        _encodingItems.Add((item, encoding));
    }

    /// <summary>An encoding as the encoding menus name it; a code page with its script, such as "Greek (Windows-1253)".</summary>
    internal static string EncodingText(ViewerEncoding encoding) => ScriptOf(encoding) is { } script
        ? Strings.Format("viewer", "code_page", script, ViewerDocument.NameOf(encoding))
        : ViewerDocument.NameOf(encoding);

    // Null for the Unicode encodings and the system's ANSI and OEM code pages.
    private static string? ScriptOf(ViewerEncoding encoding) => encoding switch
    {
        ViewerEncoding.Windows1250 => Strings.Get("viewer", "central_european"),
        ViewerEncoding.Windows1251 or ViewerEncoding.Koi8R or ViewerEncoding.Koi8U => Strings.Get("viewer", "cyrillic"),
        ViewerEncoding.Windows1252 => Strings.Get("viewer", "western_european"),
        ViewerEncoding.Windows1253 => Strings.Get("viewer", "greek"),
        ViewerEncoding.Windows1254 => Strings.Get("viewer", "turkish"),
        ViewerEncoding.Windows1255 => Strings.Get("viewer", "hebrew"),
        ViewerEncoding.Windows1256 => Strings.Get("viewer", "arabic"),
        ViewerEncoding.Windows1257 => Strings.Get("viewer", "baltic"),
        ViewerEncoding.Windows1258 => Strings.Get("viewer", "vietnamese"),
        ViewerEncoding.Windows874 => Strings.Get("viewer", "thai"),
        ViewerEncoding.ShiftJis => Strings.Get("viewer", "japanese"),
        ViewerEncoding.Gbk => Strings.Get("viewer", "simplified_chinese"),
        ViewerEncoding.Big5 => Strings.Get("viewer", "traditional_chinese"),
        ViewerEncoding.EucKr => Strings.Get("viewer", "korean"),
        _ => null
    };

    // Find and Go to share the bar above the page, so one of them shows at a time.
    private void ShowFind()
    {
        if (Model.IsPicture)
            return;
        GoToBar.Visibility = Visibility.Collapsed;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
    }

    private void ShowGoTo()
    {
        if (!Model.ShowsPage)
            return;
        FindBar.Visibility = Visibility.Collapsed;
        ShowGoToHint();
        GoToBar.Visibility = Visibility.Visible;
        GoToBox.Focus(FocusState.Programmatic);
        GoToBox.SelectAll();
    }

    private void ShowGoToHint() => GoToBox.PlaceholderText = Model.IsHex
        ? Strings.Get("viewer", "go_to_hex_placeholder")
        : Strings.Get("viewer", "go_to_text_placeholder");

    private void HideGoTo()
    {
        // Focus moves first, because Windows drops the focus of a control that hides.
        Document.Focus(FocusState.Programmatic);
        GoToBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>Goes to the place typed; text that names no place keeps the bar open, and the status line says why.</summary>
    private void GoTo()
    {
        if (Model.GoTo(GoToBox.Text))
            HideGoTo();
    }

    private void HideFind()
    {
        // Focus moves first, because Windows drops the focus of a control that hides.
        Document.Focus(FocusState.Programmatic);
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

    // The window's keys, as in Total Commander's Lister. Letter and digit keys act only while the
    // page has the focus, so they type in the Find box; Alt leaves the menus' access keys alone.
    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_isClosed || IsDown(VirtualKey.Menu))
            return;
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        var inFind = ReferenceEquals(focused, FindBox);
        var inGoTo = ReferenceEquals(focused, GoToBox);
        var onPage = ReferenceEquals(focused, Document);
        var onPicture = ReferenceEquals(focused, PictureArea);
        // A button holds the focus while a file failed, so the next file and the other modes are still one key away.
        var onMessage = ReferenceEquals(focused, RetryButton) || ReferenceEquals(focused, ShowTextButton) ||
            ReferenceEquals(focused, ShowHexButton);
        var control = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);
        var repeat = args.KeyStatus.WasKeyDown;

        args.Handled = true;
        switch (args.Key)
        {
            // A held Esc closes one Viewer, not the ones behind it.
            case VirtualKey.Escape when !repeat:
                if (Model.CancelWork())
                    return;
                if (inFind)
                    HideFind();
                else if (inGoTo)
                    HideGoTo();
                else
                    Close();
                return;
            case VirtualKey.Escape:
                return;
            case VirtualKey.F10 when !control && !shift:
                Close();
                return;
            case VirtualKey.F2 when !control && !shift:
                Model.Reload.Execute(null);
                return;
            // The repeats of the F3 that opened this Viewer are ignored until the key is released.
            case VirtualKey.F3 when !control:
                if (!repeat || _sawF3Released)
                    Find(forward: !shift);
                return;
            case VirtualKey.F7 when !control && !shift:
            case VirtualKey.F when control && !shift:
                ShowFind();
                return;
            case VirtualKey.Enter when inFind:
                Find(forward: !shift);
                return;
            case VirtualKey.G when control && !shift:
                ShowGoTo();
                return;
            case VirtualKey.Enter when inGoTo:
                GoTo();
                return;
            case VirtualKey.C when control && !shift && !inFind && !inGoTo:
                Model.Copy.Execute(null);
                return;
            case VirtualKey.A when control && !shift && !inFind && !inGoTo:
                Model.SelectAll.Execute(null);
                return;
            case VirtualKey.Home when control && !shift && onPage:
                Model.GoToStart();
                return;
            case VirtualKey.End when control && !shift && onPage:
                Model.GoToEnd();
                return;
            case VirtualKey.Add or PlusKey when control && !shift:
                Zoom(1);
                return;
            case VirtualKey.Subtract or MinusKey when control && !shift:
                Zoom(-1);
                return;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when control && !shift:
                Zoom(0);
                return;
        }
        args.Handled = !control && !shift &&
            (onPage ? PageKey(args.Key) : onPicture ? PictureKey(args.Key) : onMessage && ContentKey(args.Key));
    }

    // The scroll viewer takes the arrow keys, and for a picture also the page keys, itself.
    private bool PictureKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.PageDown:
                return Model.StepPage(1);
            case VirtualKey.PageUp:
                return Model.StepPage(-1);
            case VirtualKey.Home:
                return Model.StepPage(int.MinValue);
            case VirtualKey.End:
                return Model.StepPage(int.MaxValue);
            case VirtualKey.F when Model.ShowsImage:
                SetFit(!_fitsWindow);
                return true;
            case VirtualKey.Add:
                Zoom(1);
                return true;
            case VirtualKey.Subtract:
                Zoom(-1);
                return true;
            default:
                return ContentKey(key);
        }
    }

    private bool PageKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Up:
                Model.ScrollRows(-1);
                return true;
            case VirtualKey.Down:
                Model.ScrollRows(1);
                return true;
            case VirtualKey.PageUp:
                Model.ScrollPages(-1);
                return true;
            case VirtualKey.PageDown:
                Model.ScrollPages(1);
                return true;
            case VirtualKey.Home:
                Model.GoToStart();
                return true;
            case VirtualKey.End:
                Model.GoToEnd();
                return true;
            case VirtualKey.Left when Document.HorizontalScrollMode == ScrollMode.Enabled:
            case VirtualKey.Right when Document.HorizontalScrollMode == ScrollMode.Enabled:
                var step = (key == VirtualKey.Left ? -4 : 4) * _cellWidth;
                Document.ChangeView(Math.Max(0, Document.HorizontalOffset + step), null, null);
                return true;
            // The keypad's plus and minus change the font size, as in Lister.
            case VirtualKey.Add:
                Zoom(1);
                return true;
            case VirtualKey.Subtract:
                Zoom(-1);
                return true;
            case VirtualKey.W:
                Model.ToggleWrap.Execute(null);
                return true;
            default:
                return ContentKey(key);
        }
    }

    // The keys that act whatever the file shows as, also while a message shows in its place.
    private bool ContentKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Q:
                Close();
                return true;
            case VirtualKey.N:
                Model.NextFile.Execute(null);
                return true;
            case VirtualKey.P:
                Model.PreviousFile.Execute(null);
                return true;
            case VirtualKey.Number1:
            case VirtualKey.NumberPad1:
                Model.ShowText.Execute(null);
                return true;
            case VirtualKey.Number3:
            case VirtualKey.NumberPad3:
                Model.ShowHex.Execute(null);
                return true;
            case VirtualKey.Number4:
            case VirtualKey.NumberPad4:
                Model.ShowPicture.Execute(null);
                return true;
            case VirtualKey.A:
                Model.ChooseEncoding(ViewerEncoding.Ansi).Execute(null);
                return true;
            case VirtualKey.S:
                Model.ChooseEncoding(ViewerEncoding.Oem).Execute(null);
                return true;
            case VirtualKey.Number7:
                Model.ChooseEncoding(ViewerEncoding.Utf8).Execute(null);
                return true;
            case VirtualKey.Number6:
                Model.ChooseEncoding(ViewerEncoding.Utf16LittleEndian).Execute(null);
                return true;
            default:
                return false;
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
                Model.GoToStart();
                break;
            case ScrollEventType.Last:
                Model.GoToEnd();
                break;
            case ScrollEventType.ThumbTrack:
            case ScrollEventType.ThumbPosition:
                Model.ScrollTo(args.NewValue / ScrollRange);
                break;
        }
    }

    private void OnWheel(object sender, PointerRoutedEventArgs args)
    {
        var properties = args.GetCurrentPoint(Document).Properties;
        if (properties.IsHorizontalMouseWheel)
            return;
        args.Handled = true;
        if (IsDown(VirtualKey.Control))
        {
            // One notch of a wheel is 120 units; a precision touchpad sends smaller steps that add up.
            _zoomWheel += properties.MouseWheelDelta;
            var steps = _zoomWheel / 120;
            _zoomWheel -= steps * 120;
            if (steps != 0)
                Zoom(steps);
            return;
        }
        // A precision touchpad sends small steps, so they add up to whole rows.
        _wheel += properties.MouseWheelDelta;
        var rows = _wheel / WheelPerRow;
        _wheel -= rows * WheelPerRow;
        Model.ScrollRows(-rows);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(Page);
        if (!point.Properties.IsLeftButtonPressed || !Model.IsPageShown)
            return;
        Document.Focus(FocusState.Pointer);
        var cell = CellAt(point.Position);
        Model.PressAt(cell.Row, cell.Column, extend: IsDown(VirtualKey.Shift));
        _dragCell = Document.CapturePointer(args.Pointer) ? ((int)cell.Row, (int)cell.Column) : null;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_dragCell is not { } last)
            return;
        var cell = CellAt(args.GetCurrentPoint(Page).Position);
        // The model renders the page for each new selection, so a move within one cell does nothing.
        if (last == ((int)cell.Row, (int)cell.Column))
            return;
        _dragCell = ((int)cell.Row, (int)cell.Column);
        Model.DragTo(cell.Row, cell.Column);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_dragCell is null)
            return;
        _dragCell = null;
        Document.ReleasePointerCapture(args.Pointer);
    }

    private (int Row, double Column) CellAt(Point point) =>
        ((int)Math.Floor(point.Y / _lineHeight), point.X / _cellWidth);

    /// <summary>Puts text on the clipboard. Another program can hold the clipboard open for a moment, so
    /// it tries again a few times without making the window wait.</summary>
    /// <returns>False when the clipboard stayed busy.</returns>
    private async Task<bool> PutOnClipboardAsync(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (_isClosed)
                return true;
            try
            {
                Clipboard.SetContent(package);
                return true;
            }
            catch (COMException)
            {
                await Task.Delay(50);
            }
        }
        return false;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        s_open.Remove(this);
        if (_restoredPlacement is { } placement)
            Placement = placement with { Maximized = _maximized };
        Strings.Changed -= ApplyText;
        Model.PropertyChanged -= OnModelChanged;
        _pageRender?.Cancel();
        // The decoded picture can hold 128 MiB, so it goes with the window, not when the window is collected.
        Picture.Source = null;
        _ =Work.ObserveAsync(Model.CloseAsync());
        // Windows would otherwise activate whichever window was behind the Viewer. A main window
        // that the person minimized or hid stays so.
        var main = _main.AppWindow;
        if (_activatesMain && main.IsVisible &&
            main.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            _main.Activate();
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
