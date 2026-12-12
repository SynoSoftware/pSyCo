using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.Storage;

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
        if (_inspector.Preview is InspectorPreview.Message message)
            MessageText.Text = message.Text;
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
        PageScroller.Visibility = Shows(preview is InspectorPreview.Page);
        Picture.Visibility = Shows(preview is InspectorPreview.Picture);
        Message.Visibility = Shows(preview is InspectorPreview.Message);
        Picture.Source = null;
        PageText.Text = string.Empty;

        switch (preview)
        {
            case InspectorPreview.Page page:
                PageText.Text = page.Text;
                PageScroller.ChangeView(0, 0, null, disableAnimation: true);
                break;
            case InspectorPreview.Picture picture:
                _ = Work.ObserveAsync(ShowPictureAsync(picture));
                break;
            case InspectorPreview.Message message:
                MessageText.Text = message.Text;
                OpenButton.Visibility = Shows(message.CanOpen);
                break;
        }
    }

    /// <summary>Opens and decodes the image without the window's thread waiting, at the stage's width.</summary>
    private async Task ShowPictureAsync(InspectorPreview.Picture picture)
    {
        var bitmap = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelWidth = Stage.ActualWidth > PictureMargin
                ? (int)Math.Ceiling(Stage.ActualWidth - PictureMargin) : FallbackDecodeWidth,
        };
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(picture.Path);
            using var stream = await file.OpenReadAsync();
            if (!ReferenceEquals(_inspector.Preview, picture))
                return;
            await bitmap.SetSourceAsync(stream);
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _inspector.ReportPictureFailure(picture, ViewerDocument.Describe(error));
            return;
        }
        if (ReferenceEquals(_inspector.Preview, picture))
            Picture.Source = bitmap;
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
