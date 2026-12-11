using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace Syno.SyCo.Services.Desktop;

/// <summary>The text on the clipboard. Call it on a window's thread, which Windows' clipboard requires.</summary>
internal static class ClipboardText
{
    /// <returns>The clipboard's text; null when it holds none or another program keeps it open.</returns>
    internal static async Task<string?> ReadAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
        }
        catch (COMException)
        {
            return null;
        }
    }
}
