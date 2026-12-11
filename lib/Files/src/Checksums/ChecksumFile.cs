using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Syno.Files;

/// <summary>One line of a checksum file, as read.</summary>
internal abstract record ChecksumLine(int Number)
{
    /// <param name="Name">The listed path, with Windows separators, relative to the checksum file's folder unless rooted.</param>
    /// <param name="Kind">Null when the line names a method that pSyCo does not compute.</param>
    internal sealed record Entry(int Number, string Name, ChecksumKind? Kind, string Method, string Expected) : ChecksumLine(Number);
    internal sealed record Unreadable(int Number) : ChecksumLine(Number);
}

/// <summary>Reads and writes checksum files in the formats that Total Commander and the GNU and OpenSSL tools use.</summary>
internal static partial class ChecksumFile
{
    private static readonly Dictionary<string, ChecksumKind> MethodNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CRC32"] = ChecksumKind.Crc32, ["MD5"] = ChecksumKind.Md5, ["SHA1"] = ChecksumKind.Sha1,
        ["SHA256"] = ChecksumKind.Sha256, ["SHA384"] = ChecksumKind.Sha384, ["SHA512"] = ChecksumKind.Sha512,
        ["SHA3-256"] = ChecksumKind.Sha3_256, ["SHA3-384"] = ChecksumKind.Sha3_384, ["SHA3-512"] = ChecksumKind.Sha3_512,
        ["SHA3_256"] = ChecksumKind.Sha3_256, ["SHA3_384"] = ChecksumKind.Sha3_384, ["SHA3_512"] = ChecksumKind.Sha3_512,
        ["BLAKE3"] = ChecksumKind.Blake3
    };

    private static readonly Dictionary<string, ChecksumKind> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".sfv"] = ChecksumKind.Crc32, [".md5"] = ChecksumKind.Md5, [".md5sum"] = ChecksumKind.Md5, [".md5sums"] = ChecksumKind.Md5,
        [".sha"] = ChecksumKind.Sha1, [".sha1"] = ChecksumKind.Sha1, [".sha1sum"] = ChecksumKind.Sha1, [".sha1sums"] = ChecksumKind.Sha1,
        [".sha256"] = ChecksumKind.Sha256, [".sha256sum"] = ChecksumKind.Sha256, [".sha256sums"] = ChecksumKind.Sha256,
        [".sha384"] = ChecksumKind.Sha384, [".sha512"] = ChecksumKind.Sha512, [".sha512sum"] = ChecksumKind.Sha512,
        [".sha512sums"] = ChecksumKind.Sha512,
        [".sha3_256"] = ChecksumKind.Sha3_256, [".sha3-256"] = ChecksumKind.Sha3_256,
        [".sha3_384"] = ChecksumKind.Sha3_384, [".sha3-384"] = ChecksumKind.Sha3_384,
        [".sha3_512"] = ChecksumKind.Sha3_512, [".sha3-512"] = ChecksumKind.Sha3_512,
        [".blake3"] = ChecksumKind.Blake3, [".bk3"] = ChecksumKind.Blake3
    };

    /// <summary>The kind that a checksum file's name implies, such as <c>photos.sha256</c> or <c>md5sums</c>.</summary>
    internal static ChecksumKind? KindFromName(string fileName)
    {
        if (Extensions.TryGetValue(Path.GetExtension(fileName), out var kind))
            return kind;
        return Extensions.TryGetValue("." + Path.GetFileName(fileName), out kind) ? kind : null;
    }

    /// <summary>
    /// Opens a checksum file in UTF-8 with a byte order mark, UTF-16 with or without one, UTF-8 without one when
    /// all of the file is valid UTF-8, or else ANSI. Disposes the stream if it cannot be read.
    /// </summary>
    internal static StreamReader OpenReader(Stream stream)
    {
        try
        {
            Span<byte> start = stackalloc byte[3];
            var read = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            stream.Position = 0;
            Encoding encoding = read switch
            {
                >= 3 when start[0] == 0xEF && start[1] == 0xBB && start[2] == 0xBF => new UTF8Encoding(false),
                >= 2 when start[0] == 0xFF && start[1] == 0xFE => new UnicodeEncoding(bigEndian: false, byteOrderMark: false),
                >= 2 when start[0] == 0xFE && start[1] == 0xFF => new UnicodeEncoding(bigEndian: true, byteOrderMark: false),
                >= 2 when start[0] != 0 && start[1] == 0 => new UnicodeEncoding(bigEndian: false, byteOrderMark: false),
                >= 2 when start[0] == 0 && start[1] != 0 => new UnicodeEncoding(bigEndian: true, byteOrderMark: false),
                // Linux tools write UTF-8 without a byte order mark. Total Commander reads such a file as ANSI
                // and then reports names with non-ASCII characters as missing.
                _ => IsUtf8(stream) ? new UTF8Encoding(false) : Ansi()
            };
            stream.Position = 0;
            // A byte order mark is read as U+FEFF, which Read removes at the start of each line.
            return new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static bool IsUtf8(Stream stream)
    {
        var decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetDecoder();
        var bytes = new byte[64 * 1024];
        // The decoder keeps up to 3 bytes of a character split between two reads.
        var chars = new char[bytes.Length + 4];
        try
        {
            int read;
            do
            {
                read = stream.Read(bytes);
                _ = decoder.GetChars(bytes.AsSpan(0, read), chars, flush: read == 0);
            }
            while (read > 0);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <param name="fileKind">The kind that the checksum file's name implies, used when a line does not name one.</param>
    internal static IEnumerable<ChecksumLine> Read(TextReader reader, ChecksumKind? fileKind, CancellationToken token)
    {
        var number = 0;
        while (reader.ReadLine() is { } text)
        {
            token.ThrowIfCancellationRequested();
            number++;
            var line = text.AsSpan().TrimStart('﻿');
            if (line.IsWhiteSpace() || line[0] == ';')
                continue;
            yield return Parse(number, line.ToString(), fileKind);
        }
    }

    private static ChecksumLine Parse(int number, string line, ChecksumKind? fileKind)
    {
        if (fileKind == ChecksumKind.Crc32 && Sfv().Match(line) is { Success: true } listed)
            return Line(listed.Groups["name"].Value, ChecksumKind.Crc32, "CRC32", listed.Groups["hash"].Value);
        if (Gnu().Match(line) is { Success: true } gnu)
        {
            var hash = gnu.Groups["hash"].Value;
            var kind = fileKind is { } named && named.Digits() == hash.Length ? named : ByDigits(hash.Length);
            return kind is { } known ? Line(gnu.Groups["name"].Value, known, known.ToString(), hash) : new ChecksumLine.Unreadable(number);
        }
        if (OpenSsl().Match(line) is { Success: true } openSsl)
        {
            var method = openSsl.Groups["method"].Value;
            return Line(openSsl.Groups["name"].Value, MethodNames.TryGetValue(method, out var kind) ? kind : null, method,
                openSsl.Groups["hash"].Value);
        }
        if (Sfv().Match(line) is { Success: true } sfv)
            return Line(sfv.Groups["name"].Value, ChecksumKind.Crc32, "CRC32", sfv.Groups["hash"].Value);
        return new ChecksumLine.Unreadable(number);

        ChecksumLine Line(string name, ChecksumKind? kind, string method, string hash)
        {
            name = name.Replace('/', '\\');
            if (name.StartsWith(@".\", StringComparison.Ordinal))
                name = name[2..];
            // "-" names a stream that was hashed, not a file.
            if (name.Length == 0 || name == "-" || kind is { } known && known.Digits() != hash.Length)
                return new ChecksumLine.Unreadable(number);
            return new ChecksumLine.Entry(number, name, kind, method, hash.ToLowerInvariant());
        }
    }

    private static ChecksumKind? ByDigits(int digits) => digits switch
    {
        8 => ChecksumKind.Crc32,
        32 => ChecksumKind.Md5,
        40 => ChecksumKind.Sha1,
        64 => ChecksumKind.Sha256,
        96 => ChecksumKind.Sha384,
        128 => ChecksumKind.Sha512,
        _ => null
    };

    /// <summary>Finds a CRC32 in square brackets in a file name, such as <c>episode[1234ABCD].mkv</c>.</summary>
    internal static string? CrcInName(string fileName) =>
        NameCrc().Matches(fileName) is { Count: > 0 } matches ? matches[^1].Groups["hash"].Value.ToLowerInvariant() : null;

    internal static string FormatLine(ChecksumKind kind, string name, ReadOnlySpan<byte> hash) => kind switch
    {
        ChecksumKind.Crc32 => $"{name} {Convert.ToHexString(hash)}",
        ChecksumKind.Blake3 => $"{Convert.ToHexStringLower(hash)}  {name}",
        _ => $"{Convert.ToHexStringLower(hash)} *{name}"
    };

    /// <summary>The ANSI code page, unless a name needs another one or the person chose UTF-8.</summary>
    internal static Encoding ChooseEncoding(IEnumerable<string> names, bool alwaysUtf8, bool unixFormat)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: !unixFormat);
        if (alwaysUtf8)
            return utf8;
        var page = (int)GetACP();
        var strict = CodePagesEncodingProvider.Instance.GetEncoding(page, EncoderFallback.ExceptionFallback,
            DecoderFallback.ReplacementFallback) ?? Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback,
            DecoderFallback.ReplacementFallback);
        try
        {
            foreach (var name in names)
            {
                if (!System.Text.Ascii.IsValid(name))
                    _ = strict.GetByteCount(name);
            }
            return Ansi();
        }
        catch (EncoderFallbackException)
        {
            return utf8;
        }
    }

    private static Encoding Ansi()
    {
        var page = (int)GetACP();
        return CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetACP();

    [GeneratedRegex(@"^(?<hash>[0-9A-Fa-f]{8,})(?: \*|  )(?<name>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Gnu();

    [GeneratedRegex(@"^\s*(?<method>[A-Za-z0-9_-]+)\s*\((?<name>.+)\)\s*=\s*(?<hash>[0-9A-Fa-f]+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenSsl();

    [GeneratedRegex(@"^(?<name>.+?)\s+(?<hash>[0-9A-Fa-f]{8})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Sfv();

    [GeneratedRegex(@"\[(?<hash>[0-9A-Fa-f]{8})\]", RegexOptions.CultureInvariant)]
    private static partial Regex NameCrc();
}
