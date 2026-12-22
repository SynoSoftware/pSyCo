using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>Names a problem for as long as it exists. A retry that fails again has the key of the first failure, so the page
/// keeps the row's place and selection.</summary>
/// <param name="Origin">The run the person started, not the retry that met the problem last.</param>
internal readonly record struct ProblemKey(string Source, OperationId Origin);

/// <summary>A file or folder that a Copy, Move or Unpack did not do: one that failed, or one whose name is taken at the
/// destination and that waits for an answer.</summary>
/// <remarks>The page's worker reads it. <see cref="Pressed"/>, <see cref="Programs"/> and <see cref="HasFailedAgain"/> change
/// on the UI thread, and the worker reads none of them.</remarks>
public sealed class Problem : INotifyPropertyChanged
{
    private readonly string? _base;

    private Problem(OperationActivity owner, OperationActivity origin, string source)
    {
        Owner = owner;
        Key = new(source, origin.Id);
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
            TransferFailureReason.Unreadable => ProblemReason.Unreadable,
            TransferFailureReason.TooLarge => ProblemReason.TooLarge,
            TransferFailureReason.NotFound => ProblemReason.NotFound,
            _ => ProblemReason.Other
        };
        Size = failure.Size;
    }

    internal ProblemKey Key { get; }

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
    public string Name { get; }

    /// <summary>The folder as the Folder column shows it: below the folder the operation reads.</summary>
    public string Place => _base is { Length: > 0 } @base && Folder.Length > @base.Length &&
        Folder.StartsWith(@base, StringComparison.OrdinalIgnoreCase) ? Folder[@base.Length..].TrimStart('\\')
        : StringComparer.OrdinalIgnoreCase.Equals(_base, Folder) ? Path.GetFileName(Folder) is { Length: > 0 } name ? name : Folder
        : Folder;

    public string FullPath => Key.Source;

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
            Notify(nameof(Fact));
            Notify(nameof(HasWarning));
        }
    }

    /// <summary>The programs that use the file, empty when none was found; null until the search has answered.</summary>
    internal IReadOnlyList<string>? Programs { get; set; }

    /// <summary>What helps to choose an answer: how old the file is against the existing one, how large it is, or why it
    /// failed. The other reasons say it in their group's title.</summary>
    public string Fact => Reason switch
    {
        ProblemReason.Exists when Age is { } age => age switch
        {
            > 0 => Strings.Get("problems", "newer"),
            < 0 => Strings.Get("problems", "older"),
            _ => Strings.Get("problems", "same_date")
        },
        ProblemReason.Exists => OperationText.Reason(Question!.Reason),
        ProblemReason.TooLarge when Size is { } size => ByteSize.Format(size),
        ProblemReason.Other => OperationText.Reason(Failure!.Item),
        _ => HasFailedAgain ? Strings.Get("problems", "failed_again") : string.Empty
    };

    public bool HasWarning => HasFailedAgain && Reason is not (ProblemReason.Exists or ProblemReason.TooLarge or ProblemReason.Other);

    public double RowOpacity => Pressed is null ? 1 : 0.55;

    /// <summary>How the source's date compares with the existing file's: above 0 when it is newer. Null when one is not known,
    /// or when the name belongs to another kind of entry.</summary>
    internal int? Age => Question is { Reason: TransferConflict.Replacement, SourceVersion.Modified: { } source, ExistingVersion.Modified: { } existing }
        ? source.CompareTo(existing) : null;

    /// <summary>Where the person finds the file: the source, or for an Unpack the existing file, because its source lies inside
    /// an archive.</summary>
    internal string ShownPath => Owner is TransferActivity || Question is null ? Key.Source : Question.Destination;

    /// <summary>Whether both files lie on a disk, so they can be compared.</summary>
    internal bool CanCompare => Owner is TransferActivity && Question is { Reason: not (TransferConflict.DifferentKind or TransferConflict.AmbiguousName) };

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Whether the answer fits the problem, and no other answer is being carried out.</summary>
    internal bool Takes(ProblemAnswer answer) => Pressed is null && answer switch
    {
        ProblemAnswer.Retry => Failure is { CanRetry: true } && Owner is TransferActivity { CanRetry: true },
        ProblemAnswer.KeepBoth => Question is not null,
        ProblemAnswer.Replace => Question is { CanReplace: true },
        _ => true
    };

    internal bool Contains(string text) => Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
        Path.Join(Place, Name).Contains(text, StringComparison.CurrentCultureIgnoreCase);

    internal void RefreshText() => Notify(nameof(Fact));

    // The table and UI Automation read a row's name from it.
    public override string ToString() => Name;

    private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
}
