using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Syno.Files;

public enum CompareSide { Left, Right }
public enum TextReadOnlyReason { SizeLimit, IncompatibleEncoding, UnsupportedLineBreak }

/// <summary>One decoded side of a text comparison, with the original format retained across edits.</summary>
public sealed partial class ComparisonText
{
    public const int MaxEditableBytes = 4 * 1024 * 1024;

    private static readonly SearchValues<char> Unsupported = SearchValues.Create("\0\v\f\u2028\u2029");
    private readonly Origin _origin;

    private ComparisonText(Origin origin, string text, ImmutableArray<ReadOnlyMemory<char>> lines)
    {
        _origin = origin;
        Text = text;
        Lines = lines;
        IsModified = !string.Equals(text, origin.Text, StringComparison.Ordinal) &&
            !(origin is Origin.Editable { SavedDraft: { } draft } && string.Equals(text, draft, StringComparison.Ordinal));
    }

    public string Path => _origin.Path;
    public string Text { get; }
    public ImmutableArray<ReadOnlyMemory<char>> Lines { get; }
    public TextReadOnlyReason? ReadOnlyReason => _origin is Origin.ReadOnly readOnly ? readOnly.Reason : null;
    public bool IsModified { get; }

    [SupportedOSPlatform("windows")]
    internal static ComparisonText? Decode(ComparisonSource source, ReadOnlySpan<byte> bytes, ViewerFormat format, CancellationToken token)
    {
        var decoder = ViewerEncodings.Resolve(format.Encoding);
        var body = bytes[format.TextStart..];
        var text = decoder.GetString(body, token);
        var split = Split(text, token);
        if (split.Lines.IsDefault)
            return null;

        if (bytes.Length > MaxEditableBytes)
            return ReadOnly(TextReadOnlyReason.SizeLimit);
        if (text.AsSpan().ContainsAny(Unsupported))
            return ReadOnly(TextReadOnlyReason.UnsupportedLineBreak);

        var encoding = decoder.GetStrictEncoder();
        if (!RoundTrips(encoding, text, body))
            return ReadOnly(TextReadOnlyReason.IncompatibleEncoding);
        var form = new TextForm(encoding, bytes[..format.TextStart].ToArray(), split.LineEnding, split.HasFinalLineEnding);
        var version = source.Identity is { } identity ? Version.Capture(identity, bytes) : null;
        return new(new Origin.Editable(source.Path, text, form, version), text, split.Lines);

        ComparisonText ReadOnly(TextReadOnlyReason reason) => new(new Origin.ReadOnly(source.Path, text, reason), text, split.Lines);
    }

    internal ComparisonText Edit(string text, CancellationToken token)
    {
        if (_origin is Origin.ReadOnly)
            throw new InvalidOperationException("This side of the comparison is read-only.");
        if (string.Equals(text, Text, StringComparison.Ordinal))
            return this;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(text.Length, MaxEditableBytes);
        if (text.AsSpan().ContainsAny(Unsupported))
            throw new ArgumentException("The edited text contains an unsupported line break.", nameof(text));
        var lines = Split(text, token).Lines;
        if (lines.IsDefault)
            throw new ArgumentException("The edited text exceeds the comparison line limit.", nameof(text));
        return new(_origin, text, lines);
    }

    internal ComparisonText ReplaceLines(Range target, ReadOnlySpan<ReadOnlyMemory<char>> replacement, CancellationToken token)
    {
        if (_origin is not Origin.Editable editable)
            throw new InvalidOperationException("This side of the comparison is read-only.");
        var (start, count) = target.GetOffsetAndLength(Lines.Length);
        var writer = new LineWriter(editable.Form, Text.Length, token);
        if (!writer.Append(Lines.AsSpan(0, start)) || !writer.Append(replacement) ||
            !writer.Append(Lines.AsSpan()[(start + count)..]) || writer.Finish() is not { } text)
            throw new ArgumentException("The merged text exceeds the comparison edit limit.", nameof(replacement));
        return Edit(text, token);
    }

    /// <summary>Encodes the current text in the original code page for a save, reporting unrepresentable characters.</summary>
    internal Task<ComparisonEncoding> EncodeAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Encode(cancellationToken), cancellationToken);

    internal ComparisonEncoding Encode(CancellationToken token)
    {
        if (_origin is Origin.ReadOnly readOnly)
            return new ComparisonEncoding.ReadOnly(readOnly.Reason);
        var form = ((Origin.Editable)_origin).Form;
        var content = _origin.Text;
        if (IsModified)
        {
            var writer = new LineWriter(form, Text.Length, token);
            if (!writer.Append(Lines.AsSpan()) || writer.Finish() is not { } formatted)
                return new ComparisonEncoding.SizeLimit();
            content = formatted;
        }
        try
        {
            var size = checked(form.Preamble.Length + form.Encoding.GetByteCount(content));
            if (size > MaxEditableBytes)
                return new ComparisonEncoding.SizeLimit();
            var bytes = new byte[size];
            form.Preamble.CopyTo(bytes, 0);
            form.Encoding.GetBytes(content.AsSpan(), bytes.AsSpan(form.Preamble.Length));
            token.ThrowIfCancellationRequested();
            return new ComparisonEncoding.Encoded(bytes, content);
        }
        catch (EncoderFallbackException error)
        {
            return new ComparisonEncoding.Unencodable(error.Index);
        }
    }

    private static bool RoundTrips(Encoding encoding, string text, ReadOnlySpan<byte> original)
    {
        try
        {
            if (encoding.GetByteCount(text) != original.Length)
                return false;
            var bytes = ArrayPool<byte>.Shared.Rent(original.Length);
            try
            {
                var length = encoding.GetBytes(text.AsSpan(), bytes);
                return original.SequenceEqual(bytes.AsSpan(0, length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static SplitText Split(string text, CancellationToken token)
    {
        var lines = ImmutableArray.CreateBuilder<ReadOnlyMemory<char>>();
        var (crlf, lf, cr) = (0, 0, 0);
        var ended = false;
        for (var at = 0; at < text.Length;)
        {
            if (lines.Count % 4096 == 0)
                token.ThrowIfCancellationRequested();
            if (lines.Count == TextComparison.MaxTextLines)
                return default;
            var count = text.AsSpan(at).IndexOfAny('\r', '\n');
            ended = count >= 0;
            if (!ended)
            {
                lines.Add(text.AsMemory(at));
                break;
            }
            lines.Add(text.AsMemory(at, count));
            at += count + 1;
            if (text[at - 1] == '\n')
                lf++;
            else if (at < text.Length && text[at] == '\n')
            {
                crlf++;
                at++;
            }
            else
                cr++;
        }
        var ending = lf > crlf && lf >= cr ? "\n" : cr > crlf && cr > lf ? "\r" : "\r\n";
        return new(lines.ToImmutable(), ending, ended);
    }

    private abstract record Origin(string Path, string Text)
    {
        internal sealed record Editable(string Path, string Text, TextForm Form, Version? Version) : Origin(Path, Text)
        {
            internal string? SavedDraft { get; init; }
        }
        internal sealed record ReadOnly(string Path, string Text, TextReadOnlyReason Reason) : Origin(Path, Text);
    }

    private sealed record TextForm(Encoding Encoding, byte[] Preamble, string LineEnding, bool HasFinalLineEnding);
    private readonly record struct SplitText(ImmutableArray<ReadOnlyMemory<char>> Lines, string LineEnding, bool HasFinalLineEnding);

    private sealed record Version(EntryIdentity Identity, int Length, byte[] Digest)
    {
        internal static Version Capture(EntryIdentity identity, ReadOnlySpan<byte> bytes) =>
            new(identity, bytes.Length, SHA256.HashData(bytes));
    }

    private sealed class LineWriter(TextForm form, int capacity, CancellationToken token)
    {
        private readonly StringBuilder _text = new(capacity);
        private int _lines;
        private bool _lastWasEmpty;

        internal bool Append(ReadOnlySpan<ReadOnlyMemory<char>> lines)
        {
            foreach (var line in lines)
            {
                if (_lines % 4096 == 0)
                    token.ThrowIfCancellationRequested();
                if (_lines++ > 0)
                    _text.Append(form.LineEnding);
                if (line.Length > MaxEditableBytes - _text.Length)
                    return false;
                _text.Append(line.Span);
                _lastWasEmpty = line.IsEmpty;
            }
            return true;
        }

        internal string? Finish()
        {
            if (_lines > 0 && (form.HasFinalLineEnding || _lastWasEmpty))
                _text.Append(form.LineEnding);
            return _text.Length <= MaxEditableBytes ? _text.ToString() : null;
        }
    }
}

internal readonly record struct ComparisonSource(string Path, EntryIdentity? Identity);

public abstract record ComparisonEncoding
{
    private ComparisonEncoding() { }

    internal sealed record Encoded(ReadOnlyMemory<byte> Bytes, string Text) : ComparisonEncoding;

    public abstract record Failed : ComparisonEncoding;
    public sealed record ReadOnly(TextReadOnlyReason Reason) : Failed;
    /// <summary>Offset in UTF-16 code units after applying the original line endings.</summary>
    public sealed record Unencodable(int Offset) : Failed;
    public sealed record SizeLimit : Failed;
}
