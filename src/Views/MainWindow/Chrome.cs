using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SynapseCommander.Services.Desktop;
using Windows.Foundation;
using Windows.Graphics;

namespace Syno.SynapseCommander.Views;

public sealed partial class MainWindow
{
    private InputNonClientPointerSource? _captionInput;
    private bool _captionUpdateQueued;

    private async Task SetWindowIconAsync()
    {
        var icon = await Task.Run(WindowIcon.Load);
        if (_isClosing || icon.IsInvalid)
        {
            icon.Dispose();
            return;
        }

        Closed += (_, _) => icon.Dispose();
        AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(icon.DangerousGetHandle()));
    }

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

        _captionInput.SetRegionRects(NonClientRegionKind.Passthrough,
            [CaptionRect(CaptionStart, scale), CaptionRect(ThemeButton, scale)]);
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

    private void OnSwitchTheme(object sender, RoutedEventArgs args) =>
        Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;

    private void UpdateCaptionColors()
    {
        var dark = Root.ActualTheme == ElementTheme.Dark;
        var action = dark ? "Switch to Light theme" : "Switch to Dark theme";
        ThemeIcon.Glyph = dark ? Segoe.Lightbulb : Segoe.LightbulbOff;
        AutomationProperties.SetName(ThemeButton, action);
        ToolTipService.SetToolTip(ThemeButton, action);
        if (!ExtendsContentIntoTitleBar)
            return;

        var titleBar = AppWindow.TitleBar;
        titleBar.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
    }
}
