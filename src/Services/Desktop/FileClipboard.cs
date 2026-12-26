using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>The files the clipboard held when it was read.</summary>
/// <param name="IsMove">The program that put them there cut them, so a paste moves them.</param>
/// <param name="Sequence">The clipboard's change count at the read. It tells a later call whether
/// the clipboard still holds these files.</param>
internal sealed record ClipboardFiles(ImmutableArray<string> Paths, bool IsMove, uint Sequence);

/// <summary>
/// Files on the clipboard in the formats File Explorer writes and reads: the path list, and the
/// effect that says whether a paste copies or moves. Each call runs off the UI thread, because
/// the clipboard answers as slowly as the program that holds it.
/// </summary>
internal static class FileClipboard
{
    private const int Attempts = 5;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(20);
    private static readonly uint PreferredDropEffect = RegisterClipboardFormatW("Preferred DropEffect");

    /// <summary>Replaces the clipboard's content with <paramref name="paths"/>.</summary>
    /// <returns>0, or the Windows error of the last attempt.</returns>
    internal static Task<int> PutAsync(IReadOnlyList<string> paths, bool move) =>
        RetryWhileBusyAsync(() => WithClipboard(() => Put(paths, move)));

    /// <returns>The files on the clipboard; null when it holds none or stayed busy.</returns>
    internal static async Task<ClipboardFiles?> ReadAsync()
    {
        ClipboardFiles? files = null;
        await RetryWhileBusyAsync(() => WithClipboard(() =>
        {
            files = Read();
            return 0;
        })).ConfigureAwait(false);
        return files;
    }

    /// <summary>
    /// Empties the clipboard after a paste that moved <paramref name="files"/>, as File Explorer
    /// does. Anything the person copied since the read stays.
    /// </summary>
    internal static Task ClearAsync(ClipboardFiles files) => RetryWhileBusyAsync(() => WithClipboard(() =>
    {
        if (GetClipboardSequenceNumber() == files.Sequence)
            EmptyClipboard();
        return 0;
    }));

    /// <returns>0, or the Windows error of the last attempt, such as <see cref="ErrorClipboardBusy"/>.</returns>
    internal static async Task<int> RetryWhileBusyAsync(Func<int> attempt)
    {
        var error = 0;
        for (var count = 0; count < Attempts; count++)
        {
            if (count > 0)
                await Task.Delay(RetryDelay).ConfigureAwait(false);
            error = await Task.Run(attempt).ConfigureAwait(false);
            if (error != ErrorClipboardBusy)
                break;
        }
        return error;
    }

    internal static int WithClipboard(Func<int> work)
    {
        // A clipboard opened without a window cannot take data, so a message-only window owns it
        // for the call. The data stays on the clipboard after the window is destroyed.
        var window = CreateWindowExW(0, "Static", null, 0, 0, 0, 0, 0, MessageOnlyParent, 0, 0, 0);
        if (window == 0)
            return Marshal.GetLastPInvokeError();
        try
        {
            if (!OpenClipboard(window))
                return ErrorClipboardBusy;
            try
            {
                return work();
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    /// <summary>The path list in the CF_HDROP format, which a clipboard or a drag hands to other programs.</summary>
    /// <returns>The memory, which the caller owns until Windows takes it; 0 with the Windows error set when
    /// it could not be allocated.</returns>
    internal static nint AllocateDropFiles(IReadOnlyList<string> paths)
    {
        // DROPFILES, then each path with its terminator, then the list's terminator.
        var characters = 1;
        foreach (var path in paths)
            characters = checked(characters + path.Length + 1);
        var list = new char[characters];
        var offset = 0;
        foreach (var path in paths)
        {
            path.CopyTo(0, list, offset, path.Length);
            offset += path.Length + 1;
        }

        return Allocate(checked(DropFilesSize + characters * sizeof(char)), target =>
        {
            Marshal.WriteInt32(target, 0, DropFilesSize);
            Marshal.WriteInt32(target, DropFilesWideOffset, 1);
            Marshal.Copy(list, 0, target + DropFilesSize, list.Length);
        });
    }

    private static int Put(IReadOnlyList<string> paths, bool move)
    {
        var files = AllocateDropFiles(paths);
        if (files == 0)
            return Marshal.GetLastPInvokeError();
        var effect = Allocate(sizeof(int), target => Marshal.WriteInt32(target, move ? DropEffectMove : DropEffectCopy));
        if (effect == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            GlobalFree(files);
            return error;
        }

        if (!EmptyClipboard())
        {
            var error = Marshal.GetLastPInvokeError();
            GlobalFree(files);
            GlobalFree(effect);
            return error;
        }
        // After a successful SetClipboardData Windows owns the memory.
        if (SetClipboardData(CfHdrop, files) == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            GlobalFree(files);
            GlobalFree(effect);
            return error;
        }
        if (SetClipboardData(PreferredDropEffect, effect) == 0)
        {
            // Without the effect a paste would copy what the person cut, so the list goes too.
            var error = Marshal.GetLastPInvokeError();
            GlobalFree(effect);
            EmptyClipboard();
            return error;
        }
        return 0;
    }

    private static nint Allocate(int bytes, Action<nint> fill)
    {
        var memory = GlobalAlloc(GmemMoveable | GmemZeroInit, (nuint)bytes);
        if (memory == 0)
            return 0;
        var target = GlobalLock(memory);
        if (target == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            GlobalFree(memory);
            Marshal.SetLastPInvokeError(error);
            return 0;
        }
        fill(target);
        GlobalUnlock(memory);
        return memory;
    }

    private static ClipboardFiles? Read()
    {
        var sequence = GetClipboardSequenceNumber();
        var drop = GetClipboardData(CfHdrop);
        if (drop == 0)
            return null;

        var count = DragQueryFileW(drop, AllFiles, null, 0);
        // Another program wrote the count, so it only sizes the first allocation up to a bound.
        var paths = ImmutableArray.CreateBuilder<string>((int)Math.Min(count, 4096));
        var buffer = ArrayPool<char>.Shared.Rent(MaxPath);
        try
        {
            for (uint index = 0; index < count; index++)
            {
                var length = checked((int)DragQueryFileW(drop, index, null, 0));
                if (length == 0)
                    continue;
                if (buffer.Length <= length)
                {
                    ArrayPool<char>.Shared.Return(buffer);
                    buffer = ArrayPool<char>.Shared.Rent(length + 1);
                }
                var copied = (int)DragQueryFileW(drop, index, buffer, (uint)buffer.Length);
                if (copied > 0 && copied < buffer.Length)
                    paths.Add(new string(buffer, 0, copied));
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
        return paths.Count == 0 ? null : new(paths.DrainToImmutable(), ReadsAsMove(), sequence);
    }

    private static bool ReadsAsMove() => ReadMemory(PreferredDropEffect) is { Length: >= sizeof(int) } effect &&
        (BitConverter.ToInt32(effect) & DropEffectMove) != 0;

    /// <summary>The clipboard's data in one format that is kept in memory, inside <see cref="WithClipboard"/>. Another
    /// program wrote it.</summary>
    /// <returns>Null when the clipboard has no such format.</returns>
    internal static byte[]? ReadMemory(uint format)
    {
        var memory = GetClipboardData(format);
        var size = memory == 0 ? 0 : GlobalSize(memory);
        if (size == 0 || size > (nuint)Array.MaxLength)
            return null;
        var source = GlobalLock(memory);
        if (source == 0)
            return null;
        var data = new byte[(int)size];
        Marshal.Copy(source, data, 0, data.Length);
        GlobalUnlock(memory);
        return data;
    }

    private const uint CfHdrop = 15;
    private const uint AllFiles = 0xFFFFFFFF;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private const int DropFilesSize = 20;
    private const int DropFilesWideOffset = 16;
    private const int DropEffectCopy = 1;
    private const int DropEffectMove = 2;
    private const int MaxPath = 260;
    private const nint MessageOnlyParent = -3;
    internal const int ErrorClipboardBusy = 1418;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFileW(nint hDrop, uint iFile, [Out] char[]? lpszFile, uint cch);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GlobalFree(nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nuint GlobalSize(nint hMem);
}
