using System.Collections.Immutable;
using System.Globalization;

namespace Syno.Files;

/// <summary>A captured entry and the folder that holds it. The row order defines the counter order.</summary>
public readonly record struct RenameRow(string Parent, FolderEntry Entry)
{
    public DateTimeOffset? Taken { get; init; }

    /// <summary>
    /// The name that earlier steps of the batch gave the entry, as a path below <see cref="Parent"/>; null before the
    /// first step. The name placeholders read it in place of the entry's name, and the new name keeps its folders in
    /// front. The folder and path placeholders still read the entry on disk. A row that the rule cannot name keeps it.
    /// </summary>
    public string? Step { get; init; }

    /// <summary>
    /// The name that the person typed for the entry, as a valid path below <see cref="Parent"/>; null for the rule's
    /// name. It is numbered like a rule's name when an earlier row or another entry has it.
    /// </summary>
    public string? Typed { get; init; }
}

public sealed record RenameCounter(long Start = 1, long Step = 1, int? Digits = 1);
public sealed record RenameMasks(string Name, string Extension);

public enum RenameField { Name, Extension, Search, Replacement }
public enum RenameMaskError { Unclosed, Unknown, TooLong }
public enum RenameNameError { InvalidPath, MissingModified, MissingTaken, MissingClipboard, DateOutOfRange, SearchTimedOut, NumberingUnavailable }
public enum RenameCase { Unchanged, Upper, Lower, FirstLetter, EachWord, Title }

public sealed record RenameReplace(string Search, string Replacement)
{
    public bool MatchCase { get; init; }
    public bool FirstOnly { get; init; }
    public bool IncludeExtension { get; init; }
    public bool RegularExpression { get; init; }
    public bool WholeName { get; init; }
}

public sealed record RenameTransform(RenameReplace? Replace = null, RenameCase Case = RenameCase.Unchanged);

public abstract record RenameRuleParse
{
    private RenameRuleParse() { }

    public sealed record Ready(RenameRule Rule) : RenameRuleParse;
    public sealed record Invalid(RenameField Field, int Offset, int Length, RenameMaskError Error) : RenameRuleParse;
    public sealed record InvalidExpression(RenameField Field, string Reason, int? Offset = null) : RenameRuleParse;
}

public abstract record RenameName
{
    private RenameName() { }

    public sealed record Changed(string RelativePath) : RenameName;
    public sealed record Numbered(string RelativePath, string RequestedPath) : RenameName;
    public sealed record Unchanged : RenameName;
    public sealed record Invalid(RenameNameError Error) : RenameName;
}

/// <summary>Time, formatting and optional system values captured before a preview.</summary>
public sealed record RenameContext(DateTimeOffset Opened, DateTimeOffset Changed, CultureInfo Culture)
{
    private ImmutableDictionary<string, string> _variables = ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public string? Clipboard { get; init; }
    public ImmutableDictionary<string, string> Variables
    {
        get => _variables;
        init => _variables = value.WithComparers(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Compiles the two masks once and derives names without opening the selected files.</summary>
public sealed partial class RenameRule
{
    private const int MaxMaskLength = 4 * 1024;
    private const int MaxPathLength = 32_767;
    private const int MaxComponentLength = 255;

    private readonly Mask _name;
    private readonly Mask _extension;
    private readonly RenameCounter _counter;
    private readonly NameTransform _transform;

    private RenameRule(Mask name, Mask extension, RenameCounter counter, NameTransform transform)
    {
        _name = name;
        _extension = extension;
        _counter = counter;
        _transform = transform;
    }

    public bool UsesDateTaken => _name.UsesDateTaken || _extension.UsesDateTaken;
    public bool UsesClipboard => _name.UsesClipboard || _extension.UsesClipboard;

    public static Task<RenameRuleParse> ParseAsync(RenameMasks masks, RenameCounter? counter = null,
        RenameTransform? transform = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(masks);
        ArgumentNullException.ThrowIfNull(masks.Name);
        ArgumentNullException.ThrowIfNull(masks.Extension);
        if (counter is { Digits: < 1 or > 10 })
            throw new ArgumentOutOfRangeException(nameof(counter));
        if (transform is not null && !Enum.IsDefined(transform.Case))
            throw new ArgumentOutOfRangeException(nameof(transform));
        return Task.Run(() => Parse(masks, counter ?? new(), transform ?? new(), cancellationToken), cancellationToken);
    }

    private static RenameRuleParse Parse(RenameMasks masks, RenameCounter counter, RenameTransform transform, CancellationToken token)
    {
        var stem = ParseMask(masks.Name, RenameField.Name);
        if (stem is Parsed.Error nameError)
            return nameError.Issue;
        var suffix = ParseMask(masks.Extension, RenameField.Extension);
        if (suffix is Parsed.Error extensionError)
            return extensionError.Issue;
        token.ThrowIfCancellationRequested();
        var changes = NameTransform.Parse(transform, token);
        return changes is TransformParse.Invalid invalid ? invalid.Issue
            : new RenameRuleParse.Ready(new(((Parsed.Ok)stem).Mask, ((Parsed.Ok)suffix).Mask, counter,
                ((TransformParse.Ready)changes).Transform));
    }

    /// <summary>Produces one preview outcome per captured row, in order.</summary>
    /// <remarks>Any name lookup must read captured state and may be called on a worker.</remarks>
    public Task<ImmutableArray<RenameName>> PreviewAsync(ImmutableArray<RenameRow> rows, RenameContext context, RenameNameLookup? known = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (rows.IsDefault)
            throw new ArgumentException("An initialized list of rows is required.", nameof(rows));
        return Task.Run(() =>
        {
            var captured = UsesClipboard && context.Clipboard is { Length: <= MaxPathLength } clipboard
                ? context with { Clipboard = SanitizeClipboard(clipboard) } : context;
            var results = ImmutableArray.CreateBuilder<RenameName>(rows.Length);
            var names = new PreviewNames(known, cancellationToken);
            for (var index = 0; index < rows.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = rows[index];
                if (names.Source(row.Parent) is not { } directory)
                {
                    results.Add(new RenameName.Invalid(RenameNameError.InvalidPath));
                    continue;
                }
                var name = row.Typed is { } typed ? Named(row, typed)
                    : Name(new(row, new(index, rows.Length, _counter), captured), directory.Path, cancellationToken);
                results.Add(name);
                if (name is RenameName.Invalid && row.Step is { } step)
                {
                    directory.Capture(row.Entry.Name, vacates: true);
                    names.Keep(directory, step);
                }
                else
                    directory.Capture(row.Entry.Name, name is RenameName.Changed);
            }
            names.Place(rows, results);
            return results.MoveToImmutable();
        }, cancellationToken);
    }

    private static string SanitizeClipboard(string clipboard) => string.Create(clipboard.Length, clipboard, static (target, original) =>
    {
        for (var at = 0; at < original.Length; at++)
            target[at] = "*?:|\"<>".Contains(original[at]) ? '_' : original[at];
    });

    private RenameName Name(MaskInput input, string directory, CancellationToken token)
    {
        var entry = input.Row.Entry;
        var name = _name.Render(input, token);
        if (name is Text.Invalid failure)
            return new RenameName.Invalid(failure.Error);
        var extension = _extension.Render(input, token);
        if (extension is Text.Invalid extensionFailure)
            return new RenameName.Invalid(extensionFailure.Error);
        var stem = ((Text.Made)name).Value;
        var suffix = ((Text.Made)extension).Value;
        var transformed = _transform.Apply(stem, suffix, entry.IsDirectory, token);
        if (transformed is Text.Invalid transformFailure)
            return new RenameName.Invalid(transformFailure.Error);
        var path = Normalize(directory, string.Concat(input.StepFolders, ((Text.Made)transformed).Value));
        if (path is null)
            return new RenameName.Invalid(RenameNameError.InvalidPath);
        return Named(input.Row, path);
    }

    private static RenameName Named(RenameRow row, string path) =>
        path == row.Entry.Name ? new RenameName.Unchanged() : new RenameName.Changed(path);

    private static string? Normalize(string directory, string made)
    {
        if (made.Length > MaxPathLength || made.StartsWith('\\'))
            return null;
        var relative = made.TrimEnd('\\');
        if (relative.Length == 0 || relative == ".." || relative.EndsWith(@"\..", StringComparison.Ordinal))
            return null;

        var names = relative.Split('\\');
        var depth = 0;
        if (names.Contains(".."))
        {
            var root = Path.GetPathRoot(directory)!;
            foreach (var part in directory.AsSpan(root.Length).Split('\\'))
                if (part.Start.Value != part.End.Value)
                    depth++;
        }

        var kept = 0;
        foreach (var part in names)
        {
            if (part == "..")
            {
                if (depth-- == 0)
                    return null;
                if (kept > 0 && names[kept - 1] != "..")
                    kept--;
                else
                    names[kept++] = part;
            }
            else
            {
                if (EntryEdits.NormalizeName(part) is not { Length: <= MaxComponentLength } name)
                    return null;
                names[kept++] = name;
                depth++;
            }
        }
        return string.Join('\\', names.AsSpan(0, kept));
    }
}
