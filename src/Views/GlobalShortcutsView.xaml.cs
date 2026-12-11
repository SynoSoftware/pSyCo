using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>The shortcuts that show Commander and Search from any program, on the General page of Settings.</summary>
public sealed partial class GlobalShortcutsView : UserControl
{
    internal GlobalShortcutsView(GlobalShortcutEditor model)
    {
        Model = model;
        InitializeComponent();
        CommanderBox.KeyCaptured += key => _ = Work.ObserveAsync(Model.CaptureAsync(Model.Commander, key));
        SearchBox.KeyCaptured += key => _ = Work.ObserveAsync(Model.CaptureAsync(Model.Search, key));
        // The model outlives this view, so the view stops observing it when Settings removes the view.
        Unloaded += (_, _) => Bindings.StopTracking();
    }

    internal GlobalShortcutEditor Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    internal static string WarningGlyph(string message) => message.Length == 0 ? string.Empty : Segoe.TriangleAlert;

    private void OnClearCommander(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.ClearAsync(Model.Commander));
    private void OnClearSearch(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.ClearAsync(Model.Search));
}
