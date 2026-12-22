using System.Globalization;
using System.Text;

namespace Syno.SyCo.Services.Storage;

/// <summary>The text of a file that another program may have written: UTF-8, UTF-16 or ANSI.</summary>
internal static class FileText
{
    internal static string Decode(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8.GetString(bytes[3..]),
        [0xFF, 0xFE, ..] => Encoding.Unicode.GetString(bytes[2..]),
        [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode.GetString(bytes[2..]),
        // Without a byte-order mark, a zero byte beside a letter at the start is UTF-16, as Notepad reads it.
        [not 0, 0, ..] => Encoding.Unicode.GetString(bytes),
        [0, not 0, ..] => Encoding.BigEndianUnicode.GetString(bytes),
        _ => Utf8OrAnsi(bytes)
    };

    private static string Utf8OrAnsi(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var page = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return (CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page)).GetString(bytes);
        }
    }
}
