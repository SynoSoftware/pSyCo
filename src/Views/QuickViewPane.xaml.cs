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
    private bool _isWide;

    /// <param name="caption">The pane's name in its heading, with <paramref name="keys"/> as its tooltip.</param>
    internal QuickViewPane(Inspector inspector, string caption = "Quick View", string keys = "Ctrl+Q or Esc closes Quick View")
    {
        _inspector = inspector;
        InitializeComponent();
        Caption.Text = caption;
        ToolTipService.SetToolTip(Caption, keys);
        inspector.PropertyChanged += OnInspectorChanged;
        OpenButton.Click += (_, _) => _ = Work.ObserveAsync(inspector.OpenAsync());
        Heading.Text = inspector.Title;
        Details.ItemsSource = inspector.Facts.ToArray();
        Status.Text = inspector.Status;
        ShowPreview();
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
