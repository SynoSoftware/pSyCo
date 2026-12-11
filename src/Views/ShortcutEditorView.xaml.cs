using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Commands;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>The shortcut editor on the Keyboard page of Settings, which creates it each time the page shows; its model keeps the choice.</summary>
public sealed partial class ShortcutEditorView : UserControl
{
    internal ShortcutEditorView(ShortcutEditor model)
    {
        Model = model;
        InitializeComponent();
        CommandList.ItemsSource = model.Rows;
        if (model.Selected is { } row)
            CommandList.Selection = new Selection([row], row);
        CommandList.SelectionChanged += (_, selection) =>
            Model.Select((selection.Current ?? selection.Items.FirstOrDefault()) as ShortcutRow);
        KeyBox.KeyCaptured += Model.Capture;
        // The model outlives this view, so the view stops observing it when Settings removes the view.
        Unloaded += (_, _) => Bindings.StopTracking();
    }

    internal ShortcutEditor Model { get; }

    internal static bool HasRow(ShortcutRow? row) => row is not null;
    internal static string AssignWord(bool taken) => taken ? "Replace" : "Assign";
    internal static string AssignGlyph(bool taken) => taken ? Segoe.RefreshCw : Segoe.Plus;

    private void OnAssign(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.AssignAsync());
    private void OnRemove(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.RemoveAsync());
    private void OnReset(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.ResetAsync());
    private void OnResetAll(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.ResetAllAsync());
}

/// <summary>The box that takes a pressed key for a shortcut. The window's shortcuts do not run while it has the focus.</summary>
public sealed partial class ShortcutKeyBox : TextBox
{
    public ShortcutKeyBox()
    {
        IsReadOnly = true;
        IsSpellCheckEnabled = false;
        PreviewKeyDown += OnKey;
    }

    /// <summary>Raised with each key the person presses in the box, with the modifiers held.</summary>
    internal event Action<Shortcut>? KeyCaptured;

    // Tab and Shift+Tab still move the focus, and Esc still leaves; every other key with its modifiers is the key.
    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Escape or VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or
            VirtualKey.LeftControl or VirtualKey.RightControl or VirtualKey.LeftShift or VirtualKey.RightShift or
            VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows or
            VirtualKey.CapitalLock or VirtualKey.NumberKeyLock or VirtualKey.Scroll)
            return;
        var modifiers = (IsDown(VirtualKey.Control) ? VirtualKeyModifiers.Control : VirtualKeyModifiers.None)
            | (IsDown(VirtualKey.Menu) ? VirtualKeyModifiers.Menu : VirtualKeyModifiers.None)
            | (IsDown(VirtualKey.Shift) ? VirtualKeyModifiers.Shift : VirtualKeyModifiers.None)
            | (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows) ? VirtualKeyModifiers.Windows : VirtualKeyModifiers.None);
        if (args.Key == VirtualKey.Tab && (modifiers & ~VirtualKeyModifiers.Shift) == VirtualKeyModifiers.None)
            return;
        args.Handled = true;
        KeyCaptured?.Invoke(new Shortcut(args.Key, modifiers));
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
