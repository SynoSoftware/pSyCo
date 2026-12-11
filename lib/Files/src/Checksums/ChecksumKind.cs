using System.Security.Cryptography;

namespace Syno.Files;

/// <summary>A checksum method. The SHA3 kinds exist only where Windows provides SHA3.</summary>
public enum ChecksumKind { Crc32, Md5, Sha1, Sha256, Sha384, Sha512, Sha3_256, Sha3_384, Sha3_512, Blake3 }

public static class ChecksumKinds
{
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

    /// <summary>The kind that a checksum file's name implies, such as <c>photos.sha256</c> or <c>md5sums</c>;
    /// null for a name that is not a checksum file's.</summary>
    public static ChecksumKind? FromFileName(string fileName)
    {
        if (Extensions.TryGetValue(Path.GetExtension(fileName), out var kind))
            return kind;
        return Extensions.TryGetValue("." + Path.GetFileName(fileName), out kind) ? kind : null;
    }

    public static bool IsSupported(this ChecksumKind kind) => kind switch
    {
        ChecksumKind.Sha3_256 => SHA3_256.IsSupported,
        ChecksumKind.Sha3_384 => SHA3_384.IsSupported,
        ChecksumKind.Sha3_512 => SHA3_512.IsSupported,
        _ => Enum.IsDefined(kind)
    };

    /// <summary>The extension of a checksum file of this kind, with its dot.</summary>
    public static string Extension(this ChecksumKind kind) => kind switch
    {
        ChecksumKind.Crc32 => ".sfv",
        ChecksumKind.Md5 => ".md5",
        ChecksumKind.Sha1 => ".sha",
        ChecksumKind.Sha256 => ".sha256",
        ChecksumKind.Sha384 => ".sha384",
        ChecksumKind.Sha512 => ".sha512",
        ChecksumKind.Sha3_256 => ".sha3_256",
        ChecksumKind.Sha3_384 => ".sha3_384",
        ChecksumKind.Sha3_512 => ".sha3_512",
        ChecksumKind.Blake3 => ".blake3",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>The number of hexadecimal digits of a checksum of this kind.</summary>
    public static int Digits(this ChecksumKind kind) => kind switch
    {
        ChecksumKind.Crc32 => 8,
        ChecksumKind.Md5 => 32,
        ChecksumKind.Sha1 => 40,
        ChecksumKind.Sha384 or ChecksumKind.Sha3_384 => 96,
        ChecksumKind.Sha512 or ChecksumKind.Sha3_512 => 128,
        _ => 64
    };

    /// <summary>The kinds whose checksums have this many hexadecimal digits, for a hash from the clipboard.</summary>
    public static IEnumerable<ChecksumKind> WithDigits(int digits) =>
        Enum.GetValues<ChecksumKind>().Where(kind => kind.Digits() == digits);

    internal static ChecksumHasher CreateHasher(this ChecksumKind kind) => kind switch
    {
        ChecksumKind.Crc32 => new Crc32Hasher(),
        ChecksumKind.Blake3 => new Blake3Hasher(),
        ChecksumKind.Md5 => new SystemHasher(HashAlgorithmName.MD5),
        ChecksumKind.Sha1 => new SystemHasher(HashAlgorithmName.SHA1),
        ChecksumKind.Sha256 => new SystemHasher(HashAlgorithmName.SHA256),
        ChecksumKind.Sha384 => new SystemHasher(HashAlgorithmName.SHA384),
        ChecksumKind.Sha512 => new SystemHasher(HashAlgorithmName.SHA512),
        ChecksumKind.Sha3_256 => new SystemHasher(HashAlgorithmName.SHA3_256),
        ChecksumKind.Sha3_384 => new SystemHasher(HashAlgorithmName.SHA3_384),
        ChecksumKind.Sha3_512 => new SystemHasher(HashAlgorithmName.SHA3_512),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

/// <summary>Computes one checksum over the bytes appended to it.</summary>
internal abstract class ChecksumHasher : IDisposable
{
    internal abstract void Append(ReadOnlySpan<byte> data);

    /// <summary>The checksum in the byte order that its hexadecimal form shows.</summary>
    internal abstract byte[] Finish();

    public virtual void Dispose() { }
}

internal sealed class SystemHasher(HashAlgorithmName name) : ChecksumHasher
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(name);

    internal override void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);
    internal override byte[] Finish() => _hash.GetHashAndReset();
    public override void Dispose() => _hash.Dispose();
}
