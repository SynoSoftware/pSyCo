using System.Runtime.InteropServices;
using Syno.SyCo.Commands;
using Windows.System;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// The keys that show the window from any program, registered with Windows on the main window until disposed. Use it
/// on the window's thread.
/// </summary>
internal sealed class GlobalShortcuts : IDisposable
{
    private const uint WmHotKey = 0x0312;
    private const nuint SubclassId = 0x5053_4B01;
    private const int ErrorHotKeyAlreadyRegistered = 1409;
    private const uint ModAlt = 0x1;
    private const uint ModControl = 0x2;
    private const uint ModShift = 0x4;
    private const uint ModWin = 0x8;
    private const uint ModNoRepeat = 0x4000;

    private readonly nint _window;
    private readonly WindowSubclass _subclass;
    private readonly Dictionary<GlobalShortcut, (Shortcut Key, GlobalShortcutState State)> _keys = [];

    internal GlobalShortcuts(nint window)
    {
        _window = window;
        _subclass = new WindowSubclass(window, SubclassId, OnMessage);
    }

    /// <summary>Raised on the window's thread when the person presses a registered key.</summary>
    internal event Action<GlobalShortcut>? Pressed;

    /// <summary>Raised when a shortcut's <see cref="StateOf"/> changes.</summary>
    internal event Action? Changed;

    /// <summary>
    /// A key that works from any program needs the Windows key or two of Ctrl, Alt and Shift, because a key with one
    /// of them, such as Ctrl+F, would take that key from every program.
    /// </summary>
    internal static bool Accepts(Shortcut key)
    {
        var modifiers = key.Modifiers;
        var held = (modifiers.HasFlag(VirtualKeyModifiers.Control) ? 1 : 0) + (modifiers.HasFlag(VirtualKeyModifiers.Menu) ? 1 : 0)
            + (modifiers.HasFlag(VirtualKeyModifiers.Shift) ? 1 : 0);
        return modifiers.HasFlag(VirtualKeyModifiers.Windows) || held >= 2;
    }

    internal GlobalShortcutState StateOf(GlobalShortcut shortcut) =>
        _keys.TryGetValue(shortcut, out var registration) ? registration.State : GlobalShortcutState.None;

    /// <summary>
    /// Gives the shortcut <paramref name="key"/>, or no key when null. A key that Windows refused is asked for again,
    /// because the program that held it may have ended.
    /// </summary>
    internal void Set(GlobalShortcut shortcut, Shortcut? key)
    {
        var before = StateOf(shortcut);
        if (_keys.Remove(shortcut, out var old))
        {
            if (old.Key == key && old.State == GlobalShortcutState.Registered)
            {
                _keys[shortcut] = old;
                return;
            }
            if (old.State == GlobalShortcutState.Registered)
                UnregisterHotKey(_window, Id(shortcut));
        }
        if (key is { } chosen && Accepts(chosen))
            _keys[shortcut] = (chosen, RegisterHotKey(_window, Id(shortcut), Modifiers(chosen) | ModNoRepeat, (uint)chosen.Key)
                ? GlobalShortcutState.Registered
                : Marshal.GetLastPInvokeError() == ErrorHotKeyAlreadyRegistered ? GlobalShortcutState.InUse : GlobalShortcutState.Refused);
        if (StateOf(shortcut) != before)
            Changed?.Invoke();
    }

    public void Dispose()
    {
        foreach (var (shortcut, registration) in _keys)
        {
            if (registration.State == GlobalShortcutState.Registered)
                UnregisterHotKey(_window, Id(shortcut));
        }
        _keys.Clear();
        _subclass.Dispose();
    }

    private bool OnMessage(uint message, nuint wParam, nint lParam)
    {
        if (message != WmHotKey || !Enum.IsDefined((GlobalShortcut)((int)wParam - 1)))
            return false;
        Pressed?.Invoke((GlobalShortcut)((int)wParam - 1));
        return true;
    }

    private static int Id(GlobalShortcut shortcut) => (int)shortcut + 1;

    private static uint Modifiers(Shortcut key) =>
        (key.Modifiers.HasFlag(VirtualKeyModifiers.Control) ? ModControl : 0)
        | (key.Modifiers.HasFlag(VirtualKeyModifiers.Menu) ? ModAlt : 0)
        | (key.Modifiers.HasFlag(VirtualKeyModifiers.Shift) ? ModShift : 0)
        | (key.Modifiers.HasFlag(VirtualKeyModifiers.Windows) ? ModWin : 0);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
