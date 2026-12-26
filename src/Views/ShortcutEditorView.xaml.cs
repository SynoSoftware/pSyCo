using System.ComponentModel;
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
        // Settings creates the view each time the page shows, so the table takes the language once.
        CommandList.Strings = Strings.Table;
        ShowRows();
        CommandList.SelectionChanged += (_, selection) =>
            Model.Select((selection.Current ?? selection.Items.FirstOrDefault()) as ShortcutRow);
        KeyBox.KeyCaptured += Model.Capture;
        FilterBox.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape || FilterBox.Text.Length == 0)
                return;
            args.Handled = true;
            Model.Filter = string.Empty;
        };
        model.PropertyChanged += OnModelChanged;
        // The model outlives this view, so the view stops observing it when Settings removes the view.
        Unloaded += (_, _) =>
        {
            model.PropertyChanged -= OnModelChanged;
            Bindings.StopTracking();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ShortcutEditor.Shown))
            ShowRows();
    }

    // The table says "No commands match" only while a filter hides every command.
    private void ShowRows()
    {
        var selected = Model.Selected;
        CommandList.Placeholder = Model.Filter.Trim().Length == 0 ? Placeholder.Empty : Placeholder.NoResults;
        CommandList.ItemsSource = Model.Shown;
        CommandList.Selection = selected is not null ? new Selection([selected], selected) : Selection.Empty;
    }

    internal ShortcutEditor Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    internal static bool HasRow(ShortcutRow? row) => row is not null;
    internal static string AssignWord(bool taken) =>
        taken ? Strings.Get("shortcuts", "replace") : Strings.Get("shortcuts", "assign");
    internal static string AssignGlyph(bool taken) => taken ? Segoe.ArrowLeftRight : Segoe.Plus;

    /// <summary>Why the key cannot go to the command, who has it, or why the last change was not saved.</summary>
    internal static string MessageOf(ShortcutEdit? proposal, string? saveError) => saveError is { } error
        ? Strings.Format("shortcuts", "not_saved", error)
        : proposal switch
        {
            ShortcutEdit.Refused refused => refused.Reason switch
            {
                ShortcutRefusal.WindowsKey => Strings.Get("shortcuts", "refused_windows"),
                ShortcutRefusal.Escape => Strings.Get("shortcuts", "refused_escape"),
                ShortcutRefusal.PanelKey => Strings.Get("shortcuts", "refused_panel"),
                ShortcutRefusal.PageKey => Strings.Get("shortcuts", "refused_page"),
                _ => Strings.Get("shortcuts", "refused_alt_letter"),
            },
            ShortcutEdit.Taken taken => Strings.Format("shortcuts", "used_by", taken.Owners
                .Select(owner => Strings.Caption(owner.Id))
                .Aggregate((first, next) => Strings.Format("shortcuts", "and", first, next))),
            _ => string.Empty
        };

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
