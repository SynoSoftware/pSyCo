using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Graphics;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    private InputNonClientPointerSource? _captionInput;
    private bool _captionUpdateQueued;

    private void InitializeCaption()
    {
        Root.ActualThemeChanged += (_, _) => UpdateCaptionColors();
        UpdateCaptionColors();
        if (!AppWindowTitleBar.IsCustomizationSupported())
            return;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Caption);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        _captionInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        Caption.SizeChanged += (_, _) => QueueCaptionUpdate();
        CaptionStart.SizeChanged += (_, _) => QueueCaptionUpdate();
        UpdateCaptionColors();
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => QueueCaptionUpdate();

    private void QueueCaptionUpdate()
    {
        if (_captionInput is null || _captionUpdateQueued || _isClosing)
            return;

        _captionUpdateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _captionUpdateQueued = false;
            UpdateCaption();
        });
    }

    private void UpdateCaption()
    {
        if (_captionInput is null || Root.XamlRoot is not { } xaml || _isClosing)
            return;

        var scale = xaml.RasterizationScale;
        LimitSize(scale);
        var titleBar = AppWindow.TitleBar;
        var left = Math.Max(0, titleBar.LeftInset) / scale;
        var right = Math.Max(0, titleBar.RightInset) / scale;
        if (LeftInset.Width.Value != left || RightInset.Width.Value != right)
        {
            LeftInset.Width = new GridLength(left);
            RightInset.Width = new GridLength(right);
            QueueCaptionUpdate();
            return;
        }

        PlaceTitleSearch();
        Caption.UpdateLayout();
        FrameworkElement[] controls = [CaptionStart, SearchBox, SearchButton, LanguageButton, ThemeButton];
        _captionInput.SetRegionRects(NonClientRegionKind.Passthrough,
            [.. controls.Where(static control => control.Visibility == Visibility.Visible).Select(control => CaptionRect(control, scale))]);
    }

    private RectInt32 CaptionRect(FrameworkElement element, double scale)
    {
        var bounds = element.TransformToVisual(Root)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var left = (int)Math.Floor(bounds.Left * scale);
        var top = (int)Math.Floor(bounds.Top * scale);
        return new RectInt32(left, top,
            (int)Math.Ceiling(bounds.Right * scale) - left,
            (int)Math.Ceiling(bounds.Bottom * scale) - top);
    }

    // Filled as it opens, as TinyTorrent2's language button is, so it always shows the current names and choice.
    private void OnLanguageFlyoutOpening(object? sender, object args) => FillLanguageItems(LanguageFlyout.Items);

    // The theme setting owns the theme, so the button's choice is saved and Settings shows it.
    private void OnSwitchTheme(object sender, RoutedEventArgs args) => _ = Services.Work.ObserveAsync(
        _settings.Theme.Submit(Root.ActualTheme == ElementTheme.Dark ? Theme.Light : Theme.Dark));

    private void UpdateCaptionColors()
    {
        ShowThemeButton();
        if (!ExtendsContentIntoTitleBar)
            return;

        var dark = Root.ActualTheme == ElementTheme.Dark;
        var titleBar = AppWindow.TitleBar;
        titleBar.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
    }

    private void ShowThemeButton()
    {
        var dark = Root.ActualTheme == ElementTheme.Dark;
        var action = dark ? Strings.Get("window", "light_theme") : Strings.Get("window", "dark_theme");
        ThemeIcon.Glyph = dark ? Segoe.Lightbulb : Segoe.LightbulbOff;
        AutomationProperties.SetName(ThemeButton, action);
        ToolTipService.SetToolTip(ThemeButton, action);
    }
}
