using Microsoft.UI.Input;
using Syno.SyCo.Commands;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// Reads a key that is pressed with Ctrl, Shift or Alt over a table. The table takes Enter, the arrows, Home, End and the page
/// keys with any modifier, before the window's accelerators see them, so a page offers such a key to the commands first.
/// </summary>
internal static class ModifiedKey
{
    /// <returns>Null without a modifier, and for Ctrl with Alt, which is AltGr and types.</returns>
    internal static Shortcut? Read(VirtualKey key)
    {
        var modifiers = (IsDown(VirtualKey.Control) ? VirtualKeyModifiers.Control : VirtualKeyModifiers.None) |
            (IsDown(VirtualKey.Shift) ? VirtualKeyModifiers.Shift : VirtualKeyModifiers.None) |
            (IsDown(VirtualKey.Menu) ? VirtualKeyModifiers.Menu : VirtualKeyModifiers.None);
        return modifiers == VirtualKeyModifiers.None || modifiers.HasFlag(VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu)
            ? null : new Shortcut(key, modifiers);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
