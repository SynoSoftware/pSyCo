using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Syno.Files;

public enum ViewerEncoding
{
    Ansi = 0,
    Oem = 1,
    Utf8 = 65001,
    Utf16LittleEndian = 1200,
    Utf16BigEndian = 1201,
    Windows1250 = 1250,
    Windows1251 = 1251,
    Koi8R = 20866,
    Koi8U = 21866,
    Windows1252 = 1252,
    Windows1253 = 1253,
    Windows1254 = 1254,
    Windows1255 = 1255,
    Windows1256 = 1256,
    Windows1257 = 1257,
    Windows1258 = 1258,
    Windows874 = 874,
    ShiftJis = 932,
    Gbk = 936,
    Big5 = 950,
    EucKr = 949,
}

public readonly record struct ViewerCodePage(ViewerEncoding Encoding, string Name);

public static partial class ViewerEncodings
{
    private static readonly ConcurrentDictionary<int, ViewerDecoder> Decoders = new();

    public static IReadOnlyList<ViewerCodePage> OtherCodePages { get; } = Array.AsReadOnly<ViewerCodePage>(
    [
        new(ViewerEncoding.Windows1250, "Windows-1250"),
        new(ViewerEncoding.Windows1251, "Windows-1251"),
        new(ViewerEncoding.Koi8R, "KOI8-R"),
        new(ViewerEncoding.Koi8U, "KOI8-U"),
        new(ViewerEncoding.Windows1252, "Windows-1252"),
        new(ViewerEncoding.Windows1253, "Windows-1253"),
        new(ViewerEncoding.Windows1254, "Windows-1254"),
        new(ViewerEncoding.Windows1255, "Windows-1255"),
        new(ViewerEncoding.Windows1256, "Windows-1256"),
        new(ViewerEncoding.Windows1257, "Windows-1257"),
        new(ViewerEncoding.Windows1258, "Windows-1258"),
        new(ViewerEncoding.Windows874, "Windows-874"),
        new(ViewerEncoding.ShiftJis, "Shift_JIS"),
        new(ViewerEncoding.Gbk, "GBK"),
        new(ViewerEncoding.Big5, "Big5"),
        new(ViewerEncoding.EucKr, "EUC-KR"),
    ]);

    [SupportedOSPlatform("windows")]
    internal static ViewerDecoder Resolve(ViewerEncoding encoding)
    {
        var codePage = encoding switch
        {
            ViewerEncoding.Ansi => (int)GetACP(),
            ViewerEncoding.Oem => (int)GetOEMCP(),
            _ when Enum.IsDefined(encoding) => (int)encoding,
            _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
        };
        return Decoders.GetOrAdd(codePage, static page => new ViewerDecoder(page switch
        {
            (int)ViewerEncoding.Utf8 => Encoding.UTF8,
            (int)ViewerEncoding.Utf16LittleEndian => Encoding.Unicode,
            (int)ViewerEncoding.Utf16BigEndian => Encoding.BigEndianUnicode,
            _ => CodePagesEncodingProvider.Instance.GetEncoding(page,
                EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD"))
                ?? throw new NotSupportedException($"Windows code page {page} is unavailable."),
        }));
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetACP();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();
}
