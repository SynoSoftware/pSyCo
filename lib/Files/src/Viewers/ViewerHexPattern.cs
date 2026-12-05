using System.Diagnostics.CodeAnalysis;

namespace Syno.Files;

public sealed class ViewerHexPattern
{
    public const int MaxBytes = 4 * 1024;

    private readonly byte[] _bytes;

    private ViewerHexPattern(byte[] bytes) => _bytes = bytes;

    internal ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>Accepts complete pairs of hex digits, with whitespace ignored.</summary>
    public static bool TryParse(string input, [NotNullWhen(true)] out ViewerHexPattern? pattern)
    {
        ArgumentNullException.ThrowIfNull(input);
        pattern = null;
        Span<byte> bytes = stackalloc byte[Math.Min(input.Length / 2, MaxBytes)];
        var count = 0;
        var high = -1;
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            var digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'f' => ch - 'a' + 10,
                >= 'A' and <= 'F' => ch - 'A' + 10,
                _ => -1,
            };
            if (digit < 0 || count == bytes.Length)
                return false;
            if (high < 0)
                high = digit;
            else
            {
                bytes[count++] = (byte)((high << 4) | digit);
                high = -1;
            }
        }
        if (high >= 0 || count == 0)
            return false;
        pattern = new(bytes[..count].ToArray());
        return true;
    }
}
