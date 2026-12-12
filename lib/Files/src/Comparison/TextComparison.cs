using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace Syno.Files;

public sealed record TextComparisonOptions(ViewerEncoding? LeftEncoding = null, ViewerEncoding? RightEncoding = null,
    bool CaseSensitive = false, bool IgnoreRepeatedSpaces = true);

/// <summary>One physical line from each file, numbered from one.</summary>
public readonly record struct TextLinePair(int Left, int Right);

public enum BinaryComparisonReason { Requested, Detected, TextSizeLimit, TextLineLimit }

[SupportedOSPlatform("windows")]
public abstract record ContentComparison
{
    private ContentComparison() { }

    public sealed record Text(TextComparison Result) : ContentComparison;
    public sealed record Binary(BinaryComparison Result, BinaryComparisonReason Reason) : ContentComparison;

    /// <summary>Compares the two open files and uses Hex for binary or oversized input.</summary>
    public static Task<ContentComparison> ScanAsync(ViewerFile left, ViewerFile right, TextComparisonOptions? options = null,
        bool binary = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return Task.Run(() => TextComparison.ScanCoreAsync(left, right, options ?? new(), binary, cancellationToken), cancellationToken);
    }
}

/// <summary>Decoded physical lines and their aligned changed ranges.</summary>
[SupportedOSPlatform("windows")]
public sealed partial record TextComparison
{
    public const int MaxTextBytes = 32 * 1024 * 1024;
    public const int MaxTextLines = 1_000_000;

    /// <summary>The lines that Resync paired, in order. Each pair shows in one row; the lines before and after it
    /// are aligned among themselves. A change of either text forgets them.</summary>
    public ImmutableArray<TextLinePair> Pairs { get; private init; } = [];

    private TextComparison(ComparisonText left, ComparisonText right, TextComparisonOptions options)
    {
        Left = left;
        Right = right;
        _options = options;
    }

    private TextComparison Align(CancellationToken token)
    {
        var keys = new Dictionary<string, int>(Comparer(_options));
        var leftKeys = Keys(Left.Lines, _options.IgnoreRepeatedSpaces, keys, token);
        var rightKeys = Keys(Right.Lines, _options.IgnoreRepeatedSpaces, keys, token);
        var (changes, limited) = AlignParts(leftKeys, rightKeys, keys.Count, token);
        var (spans, count, differences) = AlignRows(changes, leftKeys, rightKeys, token);
        return this with { Changes = changes, AlignmentLimited = limited, Spans = spans, RowCount = count, Differences = differences };
    }

    public ComparisonText Left { get; private init; }
    public ComparisonText Right { get; private init; }
    public ImmutableArray<TextDifference> Changes { get; private init; }
    public bool AlignmentLimited { get; private init; }
    public bool IsIdentical => Changes.IsEmpty;

    /// <summary>Pairs the chosen lines, replacing any earlier pair that crosses or shares a line with it.</summary>
    public Task<TextComparison> ResyncAsync(TextLinePair pair, CancellationToken cancellationToken = default)
    {
        if (pair.Left < 1 || pair.Left > Left.Lines.Length || pair.Right < 1 || pair.Right > Right.Lines.Length)
            throw new ArgumentOutOfRangeException(nameof(pair));
        return Task.Run(() => Resync(pair, cancellationToken), cancellationToken);
    }

    private TextComparison Resync(TextLinePair pair, CancellationToken token)
    {
        var pairs = ImmutableArray.CreateBuilder<TextLinePair>();
        var at = 0;
        while (at < Pairs.Length && Pairs[at].Left < pair.Left && Pairs[at].Right < pair.Right)
        {
            token.ThrowIfCancellationRequested();
            pairs.Add(Pairs[at++]);
        }
        if (at < Pairs.Length && Pairs[at] == pair)
            return this;
        pairs.Add(pair);
        for (; at < Pairs.Length; at++)
        {
            token.ThrowIfCancellationRequested();
            var kept = Pairs[at];
            if (kept.Left > pair.Left && kept.Right > pair.Right)
                pairs.Add(kept);
        }
        return (this with { Pairs = pairs.ToImmutable() }).Align(token);
    }

    /// <summary>Forgets every pair that Resync made and aligns the lines again; the text and Undo stay.</summary>
    public Task<TextComparison> ClearPairsAsync(CancellationToken cancellationToken = default) =>
        Pairs.IsEmpty ? Task.FromResult(this)
            : Task.Run(() => (this with { Pairs = [] }).Align(cancellationToken), cancellationToken);

    /// <summary>Returns a new comparison after an edit, leaving the previous revision available for undo.</summary>
    public Task<TextComparison> EditAsync(CompareSide side, string text, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(side))
            throw new ArgumentOutOfRangeException(nameof(side));
        ArgumentNullException.ThrowIfNull(text);
        return Task.Run(() => ApplyEdit(side, Document(side).Edit(text, cancellationToken), cancellationToken), cancellationToken);
    }

    internal static async Task<ContentComparison> ScanCoreAsync(ViewerFile left, ViewerFile right,
        TextComparisonOptions options, bool binary, CancellationToken token)
    {
        if (binary)
            return await HexAsync(BinaryComparisonReason.Requested).ConfigureAwait(false);
        if (left.Length > MaxTextBytes || right.Length > MaxTextBytes)
            return await HexAsync(BinaryComparisonReason.TextSizeLimit).ConfigureAwait(false);
        if ((options.LeftEncoding is null && left.Format.Mode == ViewerMode.Hex) ||
            (options.RightEncoding is null && right.Format.Mode == ViewerMode.Hex))
            return await HexAsync(BinaryComparisonReason.Detected).ConfigureAwait(false);

        var readLeft = ReadTextAsync(left, options.LeftEncoding, token);
        var readRight = ReadTextAsync(right, options.RightEncoding, token);
        await Task.WhenAll(readLeft, readRight).ConfigureAwait(false);
        var a = await readLeft.ConfigureAwait(false);
        var b = await readRight.ConfigureAwait(false);
        if (a is null || b is null)
            return await HexAsync(BinaryComparisonReason.TextLineLimit).ConfigureAwait(false);
        return new ContentComparison.Text(new TextComparison(a, b, options).Align(token));

        async Task<ContentComparison.Binary> HexAsync(BinaryComparisonReason reason) =>
            new(await BinaryComparison.ScanAsync(left, right, cancellationToken: token).ConfigureAwait(false), reason);
    }

    private static async Task<ComparisonText?> ReadTextAsync(ViewerFile file, ViewerEncoding? encoding, CancellationToken token)
    {
        var length = file.Length;
        var start = Math.Min(length, file.GetTextStart(encoding));
        var count = (int)length;
        var bytes = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            for (var at = 0; at < count;)
            {
                var scan = at != 0;
                var maximum = scan ? ViewerFile.MaxReadSize : ViewerFile.BlockSize;
                var size = Math.Min(count - at, maximum);
                await ComparisonRead.ReadAsync(file, at, bytes.AsMemory(at, size), token, scan).ConfigureAwait(false);
                at += size;
            }
            ComparisonRead.RequireLength(file, length);
            var format = file.Format with { Encoding = encoding ?? file.Format.Encoding, TextStart = (int)start };
            var source = new ComparisonSource(file.Path, count <= ComparisonText.MaxEditableBytes ? file.ReadIdentity() : null);
            return ComparisonText.Decode(source, bytes.AsSpan(0, count), format, token);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static int[] Keys(ImmutableArray<ReadOnlyMemory<char>> lines, bool ignoreSpaces,
        Dictionary<string, int> keys, CancellationToken token)
    {
        var result = new int[lines.Length];
        var lookup = keys.GetAlternateLookup<ReadOnlySpan<char>>();
        char[]? normalized = null;
        try
        {
            for (var at = 0; at < lines.Length; at++)
            {
                if (at % 4096 == 0)
                    token.ThrowIfCancellationRequested();
                var line = lines[at].Span;
                if (ignoreSpaces && (line.Contains('\t') || line.Contains("  ", StringComparison.Ordinal)))
                {
                    if (normalized is null || normalized.Length < line.Length)
                    {
                        if (normalized is not null)
                            ArrayPool<char>.Shared.Return(normalized);
                        normalized = ArrayPool<char>.Shared.Rent(line.Length);
                    }
                    var count = 0;
                    var space = false;
                    foreach (var ch in line)
                    {
                        var whitespace = ch is ' ' or '\t';
                        if (!whitespace || !space)
                            normalized[count++] = whitespace ? ' ' : ch;
                        space = whitespace;
                    }
                    line = normalized.AsSpan(0, count);
                }
                result[at] = Intern(line, lookup);
            }
            return result;
        }
        finally
        {
            if (normalized is not null)
                ArrayPool<char>.Shared.Return(normalized);
        }
    }

    private static StringComparer Comparer(TextComparisonOptions options) =>
        options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static int Intern(ReadOnlySpan<char> text, Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup)
    {
        if (lookup.TryGetValue(text, out var key))
            return key;
        key = lookup.Dictionary.Count;
        lookup.TryAdd(text, key);
        return key;
    }
}
