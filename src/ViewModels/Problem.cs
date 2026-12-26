using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>Names a problem for as long as it exists. A retry that fails again has the key of the first failure, so the page
/// keeps the row's place and selection.</summary>
/// <param name="Origin">The run the person started, not the retry that met the problem last.</param>
internal readonly record struct ProblemKey(string Source, OperationId Origin);

/// <summary>
/// A row of the Not done by reason table: a reason (<see cref="ReasonLine"/>) or one of its files (<see cref="Problem"/>).
/// The cells of both kinds read these values.
/// </summary>
/// <remarks>The table reads <see cref="RowKey"/>, <see cref="Children"/>, <see cref="IsExpanded"/> and the sort values on its
/// worker, so each of them is one value that the UI thread replaces whole.</remarks>
public abstract class ProblemRow : INotifyPropertyChanged
{
    /// <summary>Names the row among all rows of the table, the reasons and the files together.</summary>
    internal abstract object RowKey { get; }

    /// <summary>The reason's title, or the file's name.</summary>
    public abstract string Name { get; }

    /// <summary>The file's folder; for a reason, how many files it has.</summary>
    public abstract string Place { get; }

    /// <summary>The operation that did not do the file; empty for a reason.</summary>
    public virtual string OperationName => string.Empty;

    /// <summary>What became of the file, or of the reason's files, such as "Source newer" or "2 failed again".</summary>
    public abstract string Detail { get; }
    public abstract bool HasWarning { get; }
    public abstract string SizeText { get; }

    /// <summary>The size in bytes that the Size column sorts by; null when it is not known.</summary>
    internal abstract long? SizeValue { get; }
    public virtual double RowOpacity => 1;

    /// <summary>A reason's icon; empty for a file.</summary>
    public virtual string Glyph => string.Empty;
    public bool IsReason => Glyph.Length != 0;
    public bool IsFile => !IsReason;

    /// <summary>A file's whole path, for its tooltip; null for a reason.</summary>
    public virtual string? FullPath => null;

    internal virtual IEnumerable<ProblemRow> Children => [];
    internal virtual bool IsExpanded { get => false; set { } }

    public event PropertyChangedEventHandler? PropertyChanged;

    // The table and UI Automation read a row's name from it.
    public override string ToString() => Name;

    /// <param name="property">Empty announces every value of the row.</param>
    protected void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
}

/// <summary>A file or folder that a Copy, Move or Unpack did not do: one that failed, one that a rule left because the file at
/// the destination is not older, or one whose name is taken there and that waits for an answer.</summary>
/// <remarks>The page's worker reads it. <see cref="Pressed"/>, <see cref="Programs"/> and <see cref="HasFailedAgain"/> change
/// on the UI thread, and the worker reads none of them.</remarks>
public sealed class Problem : ProblemRow
{
    private readonly OperationActivity _origin;
    // The folder that the operation reads. The table's worker sorts by Place, so it reads this copy and not the activity.
    private readonly string? _base;

    private Problem(OperationActivity owner, OperationActivity origin, string source)
    {
        Owner = owner;
        Key = new(source, origin.Id);
        RowKey = Key;
        _origin = origin;
        _base = origin.Source;
        Folder = Path.GetDirectoryName(source) ?? string.Empty;
        Name = Path.GetFileName(source) is { Length: > 0 } name ? name : source;
    }

    internal Problem(OperationActivity owner, OperationActivity origin, TransferQuestion question) : this(owner, origin, question.Source)
    {
        Question = question;
        Reason = ProblemReason.Exists;
        Size = question.SourceVersion.Size;
    }

    internal Problem(TransferActivity owner, OperationActivity origin, TransferFailure failure) : this(owner, origin, failure.Item.Source)
    {
        Failure = failure;
        Reason = failure.Reason switch
        {
            TransferFailureReason.InUse => ProblemReason.InUse,
            TransferFailureReason.AccessDenied => ProblemReason.AccessDenied,
            TransferFailureReason.KeptNewer => ProblemReason.KeptNewer,
            TransferFailureReason.KeptSameDate => ProblemReason.KeptSameDate,
            TransferFailureReason.Unreadable => ProblemReason.Unreadable,
            TransferFailureReason.TooLarge => ProblemReason.TooLarge,
            TransferFailureReason.NotFound => ProblemReason.NotFound,
            _ => ProblemReason.Other
        };
        Size = failure.Size;
    }

    internal ProblemKey Key { get; }

    /// <summary>The key as one object, because the table compares it often.</summary>
    internal override object RowKey { get; }

    /// <summary>The run that met the problem and takes the answer.</summary>
    internal OperationActivity Owner { get; }
    internal TransferQuestion? Question { get; }
    internal TransferFailure? Failure { get; }
    internal ProblemReason Reason { get; }

    /// <summary>The place in the order in which the problems came. A retry that fails again keeps it.</summary>
    internal long Order { get; init; }

    /// <summary>Null when it is not known, as for a folder.</summary>
    internal long? Size { get; }

    internal string Folder { get; }
    public override string Name { get; }

    /// <summary>The folder as the Folder column shows it: below the folder the operation reads.</summary>
    public override string Place => PlaceBelow(_base, Folder);

    internal static string PlaceBelow(string? @base, string folder)
    {
        if (string.IsNullOrEmpty(@base) || !folder.StartsWith(@base, StringComparison.OrdinalIgnoreCase))
            return folder;
        if (folder.Length == @base.Length)
            return Path.GetFileName(folder) is { Length: > 0 } name ? name : folder;
        // D:\Photos is not above D:\Photos 2025.
        return @base.EndsWith('\\') || folder[@base.Length] == '\\' ? folder[@base.Length..].TrimStart('\\') : folder;
    }

    public override string FullPath => Key.Source;

    /// <summary>The operation that the person started, by its name in the queue, such as "Copy Invoices".</summary>
    public override string OperationName => OperationText.Title(_origin);

    /// <summary>The answer that is being carried out; null while the problem waits for one.</summary>
    internal ProblemAnswer? Pressed
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            Notify(nameof(RowOpacity));
            Notify(nameof(Detail));
        }
    }

    /// <summary>A retry of this file failed.</summary>
    internal bool HasFailedAgain
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            Notify(nameof(Detail));
            Notify(nameof(HasWarning));
        }
    }

    /// <summary>The programs that use the file, empty when none was found; null until the search has answered.</summary>
    internal IReadOnlyList<string>? Programs { get; set; }

    /// <summary>What the answer in progress does; otherwise what helps to choose an answer: how old the source is against the
    /// existing file, why the name is taken, the exact cause that no reason names, or that a retry failed.</summary>
    public override string Detail => Pressed switch
    {
        ProblemAnswer.Retry => Strings.Get("problems", "retrying"),
        ProblemAnswer.Replace => Strings.Get("problems", "replacing"),
        ProblemAnswer.KeepBoth => Strings.Get("problems", "keeping_both"),
        _ => Reason switch
        {
            ProblemReason.Exists when Age is { } age => age switch
            {
                > 0 => Strings.Get("problems", "newer"),
                < 0 => Strings.Get("problems", "older"),
                _ => Strings.Get("problems", "same_date")
            },
            ProblemReason.Exists => OperationText.Reason(Question!.Reason),
            ProblemReason.Other => OperationText.Reason(Failure!.Item),
            _ => HasFailedAgain ? Strings.Get("problems", "failed_again") : string.Empty
        }
    };

    public override bool HasWarning => Pressed is null && HasFailedAgain && Reason is not (ProblemReason.Exists or ProblemReason.Other);

    public override string SizeText => Size is { } size ? ByteSize.Format(size) : string.Empty;
    internal override long? SizeValue => Size;

    public override double RowOpacity => Pressed is null ? 1 : 0.55;

    /// <summary>How the source's date compares with the existing file's: above 0 when it is newer. Null when one is not known,
    /// or when the name belongs to another kind of entry.</summary>
    internal int? Age => Question is { Reason: TransferConflict.Replacement, SourceVersion.Modified: { } source, ExistingVersion.Modified: { } existing }
        ? source.CompareTo(existing) : null;

    /// <summary>The path and the versions of the file that has the name at the destination; null when the problem is another one.</summary>
    internal (string Path, FileVersion Source, FileVersion? Existing)? Existing => Question is { } question
        ? (question.Destination, question.SourceVersion, question.ExistingVersion)
        : Failure?.Kept is { } kept ? (kept.Path, kept.Source, kept.Version) : null;

    /// <summary>Where the person finds the file: the source, or for an Unpack the existing file, because its source lies inside
    /// an archive.</summary>
    internal string ShownPath => Owner is TransferActivity || Question is null ? Key.Source : Question.Destination;

    /// <summary>Whether both files lie on a disk, so they can be compared.</summary>
    internal bool CanCompare => Owner is TransferActivity && (Failure?.Kept is not null ||
        Question is { Reason: not (TransferConflict.DifferentKind or TransferConflict.AmbiguousName) });

    /// <summary>Whether the answer fits the problem, and no other answer is being carried out.</summary>
    internal bool Takes(ProblemAnswer answer) => Pressed is null && answer switch
    {
        ProblemAnswer.Retry => Failure is { CanRetry: true } && Owner is TransferActivity { CanRetry: true },
        ProblemAnswer.KeepBoth => Question is not null || IsKept,
        ProblemAnswer.Replace => Question is { CanReplace: true } || IsKept,
        _ => true
    };

    private bool IsKept => Failure is { Kept: not null } && Owner is TransferActivity { CanRetry: true };

    internal bool Contains(string text) => Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
        Path.Join(Place, Name).Contains(text, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>Words the row again after the language changed.</summary>
    internal void RefreshText() => Notify(string.Empty);
}
