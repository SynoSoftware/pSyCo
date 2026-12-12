using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>
/// Shows an <see cref="Inspector"/>: the entry's name, its preview, its facts and a status line. The host decides when
/// the inspector follows a list, and what Tab and Esc do in the pane. Nothing here takes the keyboard focus on its own.
/// </summary>
public sealed partial class QuickViewPane : UserControl
{
    // Used before the stage has a size, as a bound on the decoded width.
    private const int FallbackDecodeWidth = 1024;
    // The picture's margin, on both sides.
    private const int PictureMargin = 24;
    // The facts' width when they stand beside the preview, as wide as a path of about 50 characters.
    private const double SideDetailsWidth = 360;
    private readonly Inspector _inspector;
    // The host names the pane in its heading; false while the pane is Quick View, which names itself.
    private readonly bool _hostNamed;
    private bool _isWide;
    private InspectorPreview? _shown;
    // Cancels the render of the PDF page that shows when another preview or page replaces it.
    private CancellationTokenSource? _pageRender;

    /// <param name="caption">The pane's name in its heading, with <paramref name="keys"/> as its tooltip; null for Quick
    /// View's own. A host that names the pane names it again through <see cref="ShowCaption"/> when the language changes.</param>
    internal QuickViewPane(Inspector inspector, string? caption = null, string? keys = null)
    {
        _inspector = inspector;
        InitializeComponent();
        _hostNamed = caption is not null;
        if (caption is not null)
            ShowCaption(caption, keys ?? string.Empty);
        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        inspector.PropertyChanged += OnInspectorChanged;
        OpenButton.Click += (_, _) => _ = Work.ObserveAsync(inspector.OpenAsync());
        StoreButton.Click += (_, _) => _ = Work.ObserveAsync(inspector.OpenStoreAsync());
        PictureFrame.KeyDown += OnPictureKey;
        PictureFrame.PointerPressed += (_, _) => PictureFrame.Focus(FocusState.Pointer);
        Heading.Text = inspector.Title;
        Details.ItemsSource = inspector.Facts.ToArray();
        Status.Text = inspector.Status;
        ShowPreview();
        ApplyText();
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>The pane's name in its heading, with the keys that close it as its tooltip.</summary>
    internal void ShowCaption(string caption, string keys)
    {
        Caption.Text = caption;
        ToolTipService.SetToolTip(Caption, keys);
    }

    /// <summary>Shows the pane's own buttons, which run the host's acts: Close in the heading, and Open, Locate and
    /// Copy beside the status line. Quick View asks for none, so it shows none.</summary>
    internal void ShowActions(PaneActions actions)
    {
        CloseButton.Visibility = Visibility.Visible;
        Actions.Visibility = Visibility.Visible;
        CloseButton.Click += (_, _) => actions.Close();
        OpenEntryButton.Click += (_, _) => actions.Open();
        LocateButton.Click += (_, _) => actions.Locate();
        CopyPathButton.Click += (_, _) => actions.Copy();
    }

    /// <param name="canAct">Open and Locate can act on the shown entry.</param>
    /// <param name="canCopy">Copy has a selected entry whose path it can copy.</param>
    internal void EnableActions(bool canAct, bool canCopy)
    {
        OpenEntryButton.IsEnabled = canAct;
        LocateButton.IsEnabled = canAct;
        CopyPathButton.IsEnabled = canCopy;
    }

    /// <summary>Sets the text that code builds in the current language. The preview stays; nothing is read again.</summary>
    private void ApplyText()
    {
        if (!_hostNamed)
            ShowCaption(Strings.Caption(CommandId.QuickView), Strings.Get("quick_view", "keys"));
        _inspector.RefreshText();
        NamePage(_inspector.Preview);
        if (_inspector.Preview is InspectorPreview.Message message)
            MessageText.Text = message.Text;
        else if (_inspector.Preview is InspectorPreview.Names names)
            PageText.Text = names.Text;
    }

    /// <summary>Puts the keyboard on the pane's first control, so the page scrolls by keys; false when it has none.</summary>
    internal bool FocusContent() =>
        FocusManager.FindFirstFocusableElement(this) is UIElement first && first.Focus(FocusState.Keyboard);

    private void OnInspectorChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Inspector.Title):
                Heading.Text = _inspector.Title;
                break;
            case nameof(Inspector.Facts):
                Details.ItemsSource = _inspector.Facts.ToArray();
                break;
            case nameof(Inspector.Preview):
                ShowPreview();
                break;
            case nameof(Inspector.Status):
                Status.Text = _inspector.Status;
                break;
        }
    }

    private void ShowPreview()
    {
        var preview = _inspector.Preview;
        var wasNames = _shown is InspectorPreview.Names;
        // Another page of the same PDF keeps the shown one until it is rendered, so stepping does not flash.
        var samePdf = _shown is InspectorPreview.Pages before && preview is InspectorPreview.Pages after &&
            ReferenceEquals(before.Document, after.Document);
        _shown = preview;
        // Not disposed: the render may still read its token, and a source without a timer holds nothing.
        _pageRender?.Cancel();
        _pageRender = null;
        PageScroller.Visibility = Shows(preview is InspectorPreview.Page or InspectorPreview.Names);
        PictureFrame.Visibility = Shows(preview is InspectorPreview.Picture or InspectorPreview.Pages);
        Message.Visibility = Shows(preview is InspectorPreview.Message);
        if (!samePdf)
            Picture.Source = null;
        NamePage(preview);

        switch (preview)
        {
            case InspectorPreview.Page page:
                PageText.Text = page.Text;
                PageScroller.ChangeView(0, 0, null, disableAnimation: true);
                break;
            case InspectorPreview.Names names:
                PageText.Text = names.Text;
                // A change of the marks keeps the place in the list the person scrolled to.
                if (!wasNames)
                    PageScroller.ChangeView(0, 0, null, disableAnimation: true);
                break;
            case InspectorPreview.Picture picture:
                PageText.Text = string.Empty;
                _ = Work.ObserveAsync(ShowPictureAsync(picture));
                break;
            case InspectorPreview.Pages pages:
                PageText.Text = string.Empty;
                _pageRender = new CancellationTokenSource();
                _ = Work.ObserveAsync(ShowPdfPageAsync(pages, _pageRender.Token));
                break;
            case InspectorPreview.Message message:
                PageText.Text = string.Empty;
                MessageText.Text = message.Text;
                OpenButton.Visibility = Shows(message.CanOpen);
                StoreButton.Visibility = Shows(message.Note is InspectorNote.NoCodec);
                MessageButtons.Visibility = Shows(message.CanOpen || message.Note is InspectorNote.NoCodec);
                break;
            default:
                PageText.Text = string.Empty;
                break;
        }
    }

    private void NamePage(InspectorPreview? preview) => AutomationProperties.SetName(PageScroller,
        preview is InspectorPreview.Names ? Strings.Get("quick_view", "marked_names") : Strings.Get("quick_view", "page"));

    /// <summary>Opens and decodes the image without the window's thread waiting, at the stage's width.</summary>
    private async Task ShowPictureAsync(InspectorPreview.Picture picture)
    {
        var bitmap = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelWidth = Stage.ActualWidth > PictureMargin
                ? (int)Math.Ceiling(Stage.ActualWidth - PictureMargin) : FallbackDecodeWidth,
        };
        IRandomAccessStreamWithContentType stream;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(picture.Path);
            stream = await file.OpenReadAsync();
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _inspector.ReportPictureFailure(picture, ViewerDocument.Describe(error), decodeError: null);
            return;
        }
        using (stream)
        {
            if (!ReferenceEquals(_inspector.Preview, picture))
                return;
            try
            {
                await bitmap.SetSourceAsync(stream);
            }
            catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                _inspector.ReportPictureFailure(picture, ViewerDocument.Describe(error),
                    error is COMException ? error.HResult : null);
                return;
            }
        }
        if (ReferenceEquals(_inspector.Preview, picture))
            Picture.Source = bitmap;
    }

    /// <summary>Renders the PDF page off the window's thread to fit the stage in physical pixels, then shows it unless
    /// another preview or page replaced it.</summary>
    private async Task ShowPdfPageAsync(InspectorPreview.Pages pages, CancellationToken token)
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        var width = (Stage.ActualWidth > PictureMargin ? Stage.ActualWidth - PictureMargin : FallbackDecodeWidth) * scale;
        var height = (Stage.ActualHeight > PictureMargin ? Stage.ActualHeight - PictureMargin : FallbackDecodeWidth) * scale;
        var bitmap = new BitmapImage();
        try
        {
            var png = await Task.Run(() => pages.Document.RenderAsync(pages.Index, width, height, token), token);
            if (png is null || !ReferenceEquals(_inspector.Preview, pages))
                return;
            using var stream = new MemoryStream(png, writable: false).AsRandomAccessStream();
            await bitmap.SetSourceAsync(stream);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is COMException or IOException or ArgumentException)
        {
            _inspector.ReportPageFailure(pages, ViewerDocument.Describe(error));
            return;
        }
        if (ReferenceEquals(_inspector.Preview, pages))
            Picture.Source = bitmap;
    }

    /// <summary>Page Down and Page Up step through a PDF's pages; Home and End go to its first and last.</summary>
    private void OnPictureKey(object sender, KeyRoutedEventArgs args)
    {
        var step = args.Key switch
        {
            VirtualKey.PageDown => 1,
            VirtualKey.PageUp => -1,
            VirtualKey.Home => int.MinValue,
            VirtualKey.End => int.MaxValue,
            _ => 0
        };
        if (step != 0)
            args.Handled = _inspector.StepPage(step);
    }

    /// <summary>In a pane much wider than tall, as below the Search results, the facts stand beside the preview.</summary>
    private void OnBodySize(object sender, SizeChangedEventArgs args)
    {
        var wide = args.NewSize.Width > 2 * args.NewSize.Height && args.NewSize.Width > 2 * SideDetailsWidth;
        if (wide == _isWide)
            return;
        _isWide = wide;
        Grid.SetRow(DetailsScroller, wide ? 0 : 1);
        Grid.SetRowSpan(DetailsScroller, wide ? 2 : 1);
        Grid.SetColumn(DetailsScroller, wide ? 1 : 0);
        DetailsScroller.Width = wide ? SideDetailsWidth : double.NaN;
        DetailsScroller.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
    }

    private static Visibility Shows(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>The host's acts that the pane's own buttons run, so each act keeps one implementation.</summary>
internal sealed record PaneActions(Action Close, Action Open, Action Locate, Action Copy);
