using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>What reading the clipboard's text gave.</summary>
internal abstract record ClipboardTextRead
{
    internal sealed record Found(string Text) : ClipboardTextRead;

    internal sealed record NoText : ClipboardTextRead;

    /// <summary>Another program kept the clipboard open.</summary>
    internal sealed record Busy : ClipboardTextRead;
}

/// <summary>The text on the clipboard.</summary>
internal static class ClipboardText
{
    /// <remarks>Reads off the UI thread, because the clipboard answers as slowly as the program that holds it.</remarks>
    internal static async Task<ClipboardTextRead> ReadAsync()
    {
        string? text = null;
        var error = await FileClipboard.RetryWhileBusyAsync(() => FileClipboard.WithClipboard(() =>
        {
            text = Read();
            return 0;
        })).ConfigureAwait(false);
        return text is not null ? new ClipboardTextRead.Found(text)
            : error == FileClipboard.ErrorClipboardBusy ? new ClipboardTextRead.Busy() : new ClipboardTextRead.NoText();
    }

    private static string? Read()
    {
        if (FileClipboard.ReadMemory(CfUnicodeText) is not { } data)
            return null;
        var characters = MemoryMarshal.Cast<byte, char>(data.AsSpan());
        var end = characters.IndexOf('\0');
        return new string(end < 0 ? characters : characters[..end]);
    }

    private const uint CfUnicodeText = 13;
}
