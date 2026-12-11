namespace Syno.Files;

public readonly record struct ViewerHexRow(long Offset, int ByteCount, string Text)
{
    public const int Width = 16;
    private const string Digits = "0123456789ABCDEF";

    internal static ViewerHexRow Create(long length, long offset, ReadOnlySpan<byte> bytes)
    {
        Span<char> text = stackalloc char[PrefixWidth(length) + bytes.Length];
        Write(text, length, offset, bytes);
        return new(offset, bytes.Length, new string(text));
    }

    internal static int PrefixWidth(long length) => AddressWidth(length) + 3 * Width + 4;

    internal static void Write(Span<char> text, long length, long offset, ReadOnlySpan<byte> bytes)
    {
        var addressWidth = AddressWidth(length);
        var hexStart = addressWidth + 2;
        var asciiStart = PrefixWidth(length);
        text.Fill(' ');
        offset.TryFormat(text[..addressWidth], out _, addressWidth == 16 ? "X16" : "X8");
        for (var column = 0; column < bytes.Length; column++)
        {
            var value = bytes[column];
            var hex = hexStart + 3 * column + column / 8;
            WritePair(text[hex..], value);
            text[asciiStart + column] = value is >= 0x20 and <= 0x7e ? (char)value : '.';
        }
    }

    internal static void WritePair(Span<char> text, byte value)
    {
        text[0] = Digits[value >> 4];
        text[1] = Digits[value & 15];
    }

    private static int AddressWidth(long length) => length >= 1L << 32 ? 16 : 8;
}
