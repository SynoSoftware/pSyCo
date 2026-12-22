using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>An item of the notification icon's menu. An item without text is a separator.</summary>
internal sealed record NotificationMenuItem(string? Text, Action? Run);

/// <summary>
/// The application's icon in the notification area of the taskbar, with its tooltip and its menu. Use it on the main
/// window's thread. The calls that reach Explorer run one after another off that thread, because Explorer can be slow
/// to answer.
/// </summary>
internal sealed class NotificationIcon
{
    private const nuint SubclassId = 0x5053_4B02;
    private const uint IconId = 1;
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NimSetVersion = 4;
    private const uint NifMessage = 0x1;
    private const uint NifIcon = 0x2;
    private const uint NifTip = 0x4;
    private const uint NifShowTip = 0x80;
    private const uint NifInfo = 0x10;
    private const uint NiifNoSound = 0x10;
    private const int InfoCapacity = 256;
    private const int InfoTitleCapacity = 64;
    private const uint NotifyIconVersion4 = 4;
    private const uint NinSelect = 0x400;
    private const uint NinKeySelect = 0x401;
    private const uint NinBalloonUserClick = 0x405;
    private const uint WmContextMenu = 0x7B;
    private const uint WmNull = 0;
    private const uint MessageFilterAllow = 1;
    private const int SmCxSmIcon = 49;
    private const int SmMenuDropAlignment = 40;
    private const uint MfString = 0;
    private const uint MfSeparator = 0x800;
    private const uint TpmRightAlign = 0x8;
    private const uint TpmRightButton = 0x2;
    private const uint TpmNoNotify = 0x80;
    private const uint TpmReturnCmd = 0x100;
    private const int TipCapacity = 128;

    private readonly nint _window;
    private readonly Func<IReadOnlyList<NotificationMenuItem>> _menu;
    private readonly WindowSubclass _subclass;
    private readonly uint _taskbarCreated;
    // A registered message, so it cannot meet a message that WinUI posts to the same window.
    private readonly uint _callbackMessage;
    private readonly Lock _tipGate = new();
    private string _tip;
    private int _isTipQueued;
    private Task _calls = Task.CompletedTask;
    private bool _isWanted;
    private Action? _noticeClicked;
    private int _notices;
    // Read and written only by the queued calls, which run one at a time.
    private WindowIcon? _icon;
    private bool _isAdded;

    /// <param name="menu">Builds the menu each time the person opens it.</param>
    internal NotificationIcon(nint window, string tip, Func<IReadOnlyList<NotificationMenuItem>> menu)
    {
        _window = window;
        _tip = tip;
        _menu = menu;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _callbackMessage = RegisterWindowMessageW("pSyCo.NotificationIcon");
        // Explorer runs without administrator rights, and Windows drops its messages to a window that has them.
        ChangeWindowMessageFilterEx(window, _taskbarCreated, MessageFilterAllow, 0);
        ChangeWindowMessageFilterEx(window, _callbackMessage, MessageFilterAllow, 0);
        _subclass = new WindowSubclass(window, SubclassId, OnMessage);
    }

    /// <summary>
    /// Raised when the person clicks the icon, or selects it with the keyboard and presses Enter, and for a click on a
    /// notification that has no act of its own.
    /// </summary>
    internal event Action? Selected;

    /// <summary>Puts the icon in the notification area. Explorer drops it when it restarts, and the icon then returns.</summary>
    internal void Show()
    {
        if (_isWanted)
            return;
        _isWanted = true;
        Queue(Add);
    }

    internal void Remove()
    {
        if (!_isWanted)
            return;
        _isWanted = false;
        Queue(Delete);
    }

    /// <summary>Changes the tooltip. Windows shows at most 127 characters.</summary>
    internal void SetTip(string tip)
    {
        lock (_tipGate)
        {
            if (_tip == tip)
                return;
            _tip = tip;
        }
        if (_isWanted && Interlocked.Exchange(ref _isTipQueued, 1) == 0)
            Queue(ModifyTip);
    }

    /// <summary>
    /// Shows a Windows notification from the icon, without a sound. Windows 10 and 11 show it as a notification of
    /// pSyCo, and keep it in the notification centre. Windows shows at most 63 characters of the title and 255 of the text.
    /// </summary>
    /// <param name="clicked">
    /// Runs when the person clicks the notification, while it is the only one of this run. Windows does not say which
    /// notification was clicked, so after a second one a click raises <see cref="Selected"/> instead.
    /// </param>
    /// <returns>Whether Explorer took the notification; false while the icon is not in the notification area.</returns>
    internal Task<bool> ShowNoticeAsync(string title, string text, Action? clicked = null)
    {
        _noticeClicked = ++_notices == 1 ? clicked : null;
        var shown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue(() =>
        {
            var isShown = false;
            try
            {
                if (!_isAdded)
                    return;
                var data = Data(NifInfo);
                data.szInfoTitle = title.Length < InfoTitleCapacity ? title : title[..(InfoTitleCapacity - 1)];
                data.szInfo = text.Length < InfoCapacity ? text : text[..(InfoCapacity - 1)];
                data.dwInfoFlags = NiifNoSound;
                isShown = Shell_NotifyIconW(NimModify, ref data);
            }
            finally
            {
                shown.TrySetResult(isShown);
            }
        });
        return shown.Task;
    }

    /// <summary>Stops taking the icon's messages and removes the icon. Call it once, before the window is destroyed.</summary>
    internal Task CloseAsync()
    {
        _subclass.Dispose();
        _isWanted = false;
        Queue(() =>
        {
            Delete();
            _icon?.Dispose();
        });
        return _calls;
    }

    private void Queue(Action call) =>
        _calls = _calls.ContinueWith(_ => call(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private void Add()
    {
        _icon ??= WindowIcon.Load(GetSystemMetrics(SmCxSmIcon));
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        // An add for an icon that still exists fails; the change then shows that the icon is there.
        _isAdded = Shell_NotifyIconW(NimAdd, ref data) || Shell_NotifyIconW(NimModify, ref data);
        if (!_isAdded)
            return;
        data.uVersion = NotifyIconVersion4;
        Shell_NotifyIconW(NimSetVersion, ref data);
    }

    private void Delete()
    {
        if (!_isAdded)
            return;
        var data = Data(0);
        Shell_NotifyIconW(NimDelete, ref data);
        _isAdded = false;
    }

    private void ModifyTip()
    {
        Interlocked.Exchange(ref _isTipQueued, 0);
        if (!_isAdded)
            return;
        var data = Data(NifTip | NifShowTip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    private NotifyIconData Data(uint flags)
    {
        string tip;
        lock (_tipGate)
            tip = _tip;
        return new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _window,
            uID = IconId,
            uFlags = flags,
            uCallbackMessage = _callbackMessage,
            hIcon = _icon is { IsInvalid: false } icon ? icon.DangerousGetHandle() : 0,
            szTip = tip.Length < TipCapacity ? tip : tip[..(TipCapacity - 1)],
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
    }

    private bool OnMessage(uint message, nuint wParam, nint lParam)
    {
        if (message == _taskbarCreated)
        {
            if (_isWanted)
                Queue(Add);
            return false;
        }
        if (message != _callbackMessage)
            return false;
        switch ((uint)(lParam & 0xFFFF))
        {
            case NinSelect:
            case NinKeySelect:
                Selected?.Invoke();
                break;
            case NinBalloonUserClick:
                (_noticeClicked ?? Selected)?.Invoke();
                break;
            case WmContextMenu:
                ShowMenu((short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
                break;
        }
        return true;
    }

    private void ShowMenu(int x, int y)
    {
        var items = _menu();
        var menu = CreatePopupMenu();
        if (menu == 0)
            return;
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                if (items[index].Text is { } text)
                    AppendMenuW(menu, MfString, (nuint)(index + 1), text);
                else
                    AppendMenuW(menu, MfSeparator, 0, null);
            }
            // Without the foreground, the menu would stay open after a click elsewhere.
            SetForegroundWindow(_window);
            var alignment = GetSystemMetrics(SmMenuDropAlignment) != 0 ? TpmRightAlign : 0;
            var chosen = TrackPopupMenuEx(menu, TpmReturnCmd | TpmNoNotify | TpmRightButton | alignment, x, y, _window, 0);
            PostMessageW(_window, WmNull, 0, 0);
            if (chosen > 0 && chosen <= items.Count)
                items[chosen - 1].Run?.Invoke();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = TipCapacity)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = InfoCapacity)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = InfoTitleCapacity)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint changeFilter);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
