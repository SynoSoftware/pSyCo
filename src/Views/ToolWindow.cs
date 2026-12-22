using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Syno.SyCo.Services.Desktop;
using Windows.Graphics;

namespace Syno.SyCo.Views;

/// <summary>
/// What every window of the application shares: its icon and, for a window beside the main
/// window, the main window's theme and a first place on the main window's screen.
/// </summary>
internal static class ToolWindow
{
    /// <summary>Gives a window the application's icon. The icon is read from disk, so off the UI thread.</summary>
    internal static async Task SetIconAsync(Window window)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var icon = await Task.Run(WindowIcon.Load);
        if (closed || icon.IsInvalid)
        {
            icon.Dispose();
            return;
        }

        window.Closed += (_, _) => icon.Dispose();
        window.AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(icon.DangerousGetHandle()));
    }

    /// <summary>
    /// Gives a window the theme the main window shows, its title bar included, until it closes. Without
    /// a main window, it gives the window the application's theme.
    /// </summary>
    internal static void FollowTheme(Window window, Window? main)
    {
        if (main?.Content is not FrameworkElement source)
        {
            SetTheme(window, Application.Current.RequestedTheme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light);
            return;
        }
        SetTheme(window, source.ActualTheme);
        source.ActualThemeChanged += Follow;
        window.Closed += (_, _) => source.ActualThemeChanged -= Follow;

        void Follow(FrameworkElement sender, object args) => SetTheme(window, sender.ActualTheme);
    }

    private static void SetTheme(Window window, ElementTheme theme)
    {
        if (window.Content is FrameworkElement root)
            root.RequestedTheme = theme;
        window.AppWindow.TitleBar.PreferredTheme = theme switch
        {
            ElementTheme.Dark => TitleBarTheme.Dark,
            ElementTheme.Light => TitleBarTheme.Light,
            _ => TitleBarTheme.UseDefaultAppMode
        };
    }

    /// <summary>
    /// Sizes a window in effective pixels and centres it on the main window, inside the work area
    /// of the main window's screen. Without a main window, it centres the window on its own screen.
    /// </summary>
    internal static void Place(Window window, Window? main, int width, int height)
    {
        var scale = WindowScale.Of((main ?? window).AppWindow.Id);
        var area = DisplayArea.GetFromWindowId((main ?? window).AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var size = new SizeInt32(Math.Min((int)(width * scale), area.Width), Math.Min((int)(height * scale), area.Height));
        var owner = main is null ? area : new RectInt32(main.AppWindow.Position.X, main.AppWindow.Position.Y,
            main.AppWindow.Size.Width, main.AppWindow.Size.Height);
        var x = owner.X + (owner.Width - size.Width) / 2;
        var y = owner.Y + (owner.Height - size.Height) / 2;
        window.AppWindow.MoveAndResize(new RectInt32(
            Math.Clamp(x, area.X, area.X + area.Width - size.Width),
            Math.Clamp(y, area.Y, area.Y + area.Height - size.Height), size.Width, size.Height));
    }
}
