using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Syno.Files;

public enum ViewerMode { Text, Hex }
public enum ViewerEncoding { Utf8, Utf16LittleEndian, Utf16BigEndian, Ansi }

/// <summary>The opening mode and encoding, and byte offset of the text after a matching BOM.</summary>
public readonly record struct ViewerFormat(ViewerMode Mode, ViewerEncoding Encoding, int TextStart)
{
    internal static Encoding DecodeWith(ViewerEncoding encoding) => encoding switch
    {
        ViewerEncoding.Utf8 => System.Text.Encoding.UTF8,
        ViewerEncoding.Utf16LittleEndian => System.Text.Encoding.Unicode,
        ViewerEncoding.Utf16BigEndian => System.Text.Encoding.BigEndianUnicode,
        ViewerEncoding.Ansi => CodePagesEncodingProvider.Instance.GetEncoding(0,
            EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD")) ?? System.Text.Encoding.UTF8,
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    internal static Rune DecodeUtf16(ReadOnlySpan<byte> bytes, bool bigEndian, out int consumed)
    {
        if (bytes.Length == 1)
        {
            consumed = 1;
            return Rune.ReplacementChar;
        }
        var first = ReadUtf16Unit(bytes, bigEndian);
        if (Rune.TryCreate(first, out var scalar))
        {
            consumed = 2;
            return scalar;
        }
        if (bytes.Length >= 4 && Rune.TryCreate(first, ReadUtf16Unit(bytes[2..], bigEndian), out scalar))
        {
            consumed = 4;
            return scalar;
        }
        consumed = 2;
        return Rune.ReplacementChar;
    }

    internal static char ReadUtf16Unit(ReadOnlySpan<byte> bytes, bool bigEndian) =>
        (char)(bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes));

    internal static ViewerFormat Detect(ReadOnlySpan<byte> first)
    {
        if (first is [0xff, 0xfe, ..])
            return new(ViewerMode.Text, ViewerEncoding.Utf16LittleEndian, 2);
        if (first is [0xfe, 0xff, ..])
            return new(ViewerMode.Text, ViewerEncoding.Utf16BigEndian, 2);

        var mode = first.Contains((byte)0) ? ViewerMode.Hex : ViewerMode.Text;
        if (first is [0xef, 0xbb, 0xbf, ..])
            return new(mode, ViewerEncoding.Utf8, 3);
        var encoding = Utf8.IsValid(first) || EndsInPartialUtf8(first) ? ViewerEncoding.Utf8 : ViewerEncoding.Ansi;
        return new(mode, encoding, 0);
    }

    private static bool EndsInPartialUtf8(ReadOnlySpan<byte> first)
    {
        if (first.Length != ViewerFile.BlockSize)
            return false;
        var start = first.Length - 1;
        while (start > first.Length - 4 && (first[start] & 0xc0) == 0x80)
            start--;
        return Rune.DecodeFromUtf8(first[start..], out _, out _) == OperationStatus.NeedMoreData &&
            Utf8.IsValid(first[..start]);
    }
}
