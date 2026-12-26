using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

internal enum TransferMethod { Items, Sync, Mirror }

/// <summary>What a transfer would do, and the operation that it would wait for; null when it would start at once.</summary>
internal sealed record TransferAnswer(TransferFacts Facts, string? WaitsFor);

/// <summary>One of the entries that a Copy or Move can take.</summary>
public sealed class TransferRow : INotifyPropertyChanged
{
    private readonly TransferPlan _plan;
    private ExistingFiles _rule;

    internal TransferRow(TransferPlan plan, SourceFolder source, FolderEntry entry, int place)
    {
        _plan = plan;
        Source = source;
        Entry = entry;
        Place = place;
    }

    internal SourceFolder Source { get; }
    internal FolderEntry Entry { get; }
    /// <summary>The entry's place in the selection.</summary>
    internal int Place { get; }

    /// <summary>The person wants the entry. It stays wanted while it cannot go, so it goes again once there is room.</summary>
    internal bool IsWanted { get; private set; } = true;
    /// <summary>Null while nothing is known.</summary>
    internal EntryCost? Cost { get; private set; }
    internal NoFit? Refusal { get; private set; }
    /// <summary>The filter does not take the entry.</summary>
    internal bool IsLeftOut { get; private set; }
    internal bool Goes => IsWanted && CanGo;

    /// <summary>What a sort by size compares; null for a size that is not known.</summary>
    internal long? SizeKey => Cost is { Size: var size } ? size.Exact ?? (size.Least > 0 ? size.Least : (long?)null) : Entry.Size;

    public string Name => Entry.Name;
    public bool CanGo => Refusal is null && !IsLeftOut;
    public bool IsRefused => Refusal is not null;
    public string Size => Cost is { } cost ? TransferText.Size(cost.Size)
        : Entry.Size is { } size ? ByteSize.Format(size) : OperationText.None;

    /// <summary>What is at the destination, or why the entry cannot go.</summary>
    public string Existing => IsLeftOut ? Strings.Get("transfer", "left_out")
        : Cost is not { } cost ? string.Empty
        : Refusal is { } refusal ? TransferText.Reason(refusal, cost, _rule, _plan.Drive)
        : TransferText.Existing(cost, _rule);

    public bool IsIncluded
    {
        get => IsWanted;
        set
        {
            if (value != IsWanted)
                _plan.Include([this], value);
        }
    }

    /// <summary>Says whether the entry goes, for a person who hears the list.</summary>
    internal string ChoiceText => IsWanted ? Strings.Format("transfer", "included", Name) : Strings.Format("transfer", "not_included", Name);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Include(bool isWanted)
    {
        if (IsWanted == isWanted)
            return;
        IsWanted = isWanted;
        PropertyChanged?.Invoke(this, new(nameof(IsIncluded)));
    }

    /// <returns>False when nothing changed.</returns>
    internal bool Show(EntryCost? cost, NoFit? refusal, bool isLeftOut, ExistingFiles rule)
    {
        if ((Cost, Refusal, IsLeftOut, _rule) == (cost, refusal, isLeftOut, rule))
            return false;
        (Cost, Refusal, IsLeftOut, _rule) = (cost, refusal, isLeftOut, rule);
        PropertyChanged?.Invoke(this, new(string.Empty));
        return true;
    }
}

/// <summary>
/// The person's choices in the Copy, Move or Edit dialog, and what the transfer does with them. The transfer can start before
/// its cost is known: an answer fills in what the dialog says, and stops only what cannot go.
/// </summary>
internal sealed class TransferPlan
{
    /// <summary>How long a text rests before its destination is read, so a path that is being typed is not read at each key.</summary>
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(300);

    private readonly TransferPrompt _prompt;
    private ReadCancellation? _question;
    // It stays shown while a newer question runs, so nothing flashes, but then it stops nothing.
    private TransferAnswer? _answer;
    // The rows of the answer's entries, in its order.
    private ImmutableArray<TransferRow> _answered = [];

    internal TransferPlan(TransferPrompt prompt, ExistingFiles defaultRule, bool defaultVerify)
    {
        _prompt = prompt;
        Rows = [.. prompt.Sources.SelectMany(static source => source.Entries, static (source, entry) => (source, entry))
            .Select((item, place) => new TransferRow(this, item.source, item.entry, place))];
        Destination = prompt.InitialDestination;
        Rule = defaultRule;
        Verify = defaultVerify;
        if (prompt.Edited is not { } edited)
            return;
        Destination = edited.Destination;
        Rule = edited.Policy;
        Filter = edited.Filter?.Text ?? string.Empty;
        KeepFolders = edited.KeepFolders;
        Verify = edited.Verify;
        foreach (var place in edited.Unticked)
            Rows[place].Include(false);
    }

    /// <summary>Raised when a choice or an answer changed what the plan says.</summary>
    internal event Action? Changed;
    /// <summary>Names the rows whose size, or whether they can go, may have changed.</summary>
    internal event Action<IReadOnlyList<TransferRow>>? RowsChanged;

    internal ImmutableArray<TransferRow> Rows { get; }
    internal string Destination { get; private set; }
    internal ExistingFiles Rule { get; private set; }
    internal string Filter { get; private set; } = string.Empty;
    internal bool KeepFolders { get; private set; }
    internal TransferMethod Method { get; private set; }
    internal bool RunNow { get; private set; }
    internal bool Verify { get; set; }

    /// <summary>What the entries that go do at the destination; null while it is not known.</summary>
    internal TransferCost? Cost { get; private set; }

    internal FileOperationKind Kind => Method switch
    {
        TransferMethod.Sync => FileOperationKind.Sync,
        TransferMethod.Mirror => FileOperationKind.Mirror,
        _ => _prompt.Kind
    };

    /// <summary>The rule that the transfer follows. Sync and Mirror replace what differs.</summary>
    internal ExistingFiles FollowedRule => Method == TransferMethod.Items ? Rule : ExistingFiles.UpdateChanged;

    internal TransferDrive? Drive => _answer?.Facts.Drive;

    internal string Title
    {
        get
        {
            var isCopy = _prompt.Kind == FileOperationKind.Copy;
            var isEdit = _prompt.Edited is not null;
            if (Rows is [var only])
                return Method switch
                {
                    TransferMethod.Sync => Strings.Format("transfer", "sync_named", only.Name),
                    TransferMethod.Mirror => Strings.Format("transfer", "mirror_named", only.Name),
                    _ when isEdit => isCopy ? Strings.Format("transfer", "edit_copy_named", only.Name) : Strings.Format("transfer", "edit_move_named", only.Name),
                    _ => isCopy ? Strings.Format("transfer", "copy_named", only.Name) : Strings.Format("transfer", "move_named", only.Name)
                };
            var going = Rows.Count(static row => row.Goes);
            if (going == Rows.Length)
                return isEdit
                    ? isCopy ? Strings.Format("transfer", "edit_copy_many", going) : Strings.Format("transfer", "edit_move_many", going)
                    : isCopy ? Strings.Format("transfer", "copy_many", going) : Strings.Format("transfer", "move_many", going);
            return isEdit
                ? isCopy ? Strings.Format("transfer", "edit_copy_some", going, Rows.Length) : Strings.Format("transfer", "edit_move_some", going, Rows.Length)
                : isCopy ? Strings.Format("transfer", "copy_some", going, Rows.Length) : Strings.Format("transfer", "move_some", going, Rows.Length);
        }
    }

    internal bool CanRunNow => _answer is { WaitsFor: not null };

    internal string WaitsFor => _answer is not { Facts.Refusal: null } answer ? OperationText.None
        : answer.WaitsFor is not { } name ? Strings.Get("transfer", "nothing")
        : RunNow ? Strings.Format("transfer", "goes_first", name) : name;

    /// <summary>Why the destination cannot be used; null when it can, or when that is not known.</summary>
    internal string? DestinationIssue => Answered?.Facts.Refusal is { } refusal ? OperationText.Reason(refusal) : null;

    /// <summary>Why the transfer cannot start as it is; null when it can.</summary>
    internal string? Blocker
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Destination))
                return Strings.Get("transfer", "enter_destination");
            if (HasInvalidFilter)
                return Strings.Get("transfer", "enter_filter");
            if (!Rows.Any(static row => row.IsWanted))
                return Strings.Get("transfer", "nothing_included");
            if (Answered is null || Rows.Any(static row => row.Goes))
                return null;
            return Rows is [var only] ? only.Existing : Strings.Get("transfer", "nothing_goes");
        }
    }

    internal bool CanStart => Blocker is null && DestinationIssue is null;

    private bool HasInvalidFilter => Method == TransferMethod.Items && !string.IsNullOrWhiteSpace(Filter) && Mask is null;

    // Sync and Mirror keep their whole-tree meaning, so they take no filter.
    private NameMask? Mask => Method == TransferMethod.Items ? NameMask.Parse(Filter) : null;

    // The answer for the present choices; null while a question for them runs.
    private TransferAnswer? Answered => _question is null ? _answer : null;

    /// <summary>Asks what the transfer costs, for the first time.</summary>
    internal Task OpenAsync() => AskAsync(TimeSpan.Zero);

    /// <summary>Stops the running question; its answer is dropped.</summary>
    internal void Close()
    {
        _question?.Cancel();
        _question = null;
    }

    internal void SetDestination(string text)
    {
        if (Destination == text)
            return;
        Destination = text;
        Ask();
    }

    internal void SetFilter(string text)
    {
        if (Filter == text)
            return;
        Filter = text;
        Ask();
    }

    internal void SetKeepFolders(bool keepsFolders)
    {
        KeepFolders = keepsFolders;
        Ask();
    }

    internal void SetRule(ExistingFiles rule)
    {
        // Under Keep both the files get names that are not known yet, so the transfer can wait for another operation.
        var asks = (Rule == ExistingFiles.KeepBoth) != (rule == ExistingFiles.KeepBoth);
        Rule = rule;
        Price();
        if (asks)
            Ask();
    }

    internal void SetMethod(TransferMethod method)
    {
        Method = method;
        if (Filter.Length != 0)
            Ask();
        else
            Price();
    }

    internal void SetRunNow(bool runsNow)
    {
        RunNow = runsNow;
        Changed?.Invoke();
    }

    internal void Include(IReadOnlyCollection<TransferRow> rows, bool isWanted)
    {
        foreach (var row in rows)
            row.Include(isWanted);
        Price();
    }

    internal bool IsDestinationValid => _prompt.ReadDestination(Destination) is TransferDestination.Input.Accepted;

    internal TransferOptions ToOptions()
    {
        var cost = Answered is null ? null : Cost;
        if (Method != TransferMethod.Items)
        {
            TransferOptions whole = Method == TransferMethod.Sync ? new TransferOptions.Sync(Destination) : new TransferOptions.Mirror(Destination);
            return whole with { Cost = cost, RunNow = RunNow };
        }

        // An entry that the filter leaves out stays in the selection, because the operation counts it.
        var isKnown = Answered is not null;
        var going = Rows.Where(row => row.IsWanted && !(isKnown && row.IsRefused)).ToArray();
        return new TransferOptions.Items(Destination, Rule)
        {
            Filter = Mask,
            KeepFolders = KeepFolders,
            Verify = Verify,
            Unticked = [.. Rows.Where(static row => !row.IsWanted).Select(static row => row.Place)],
            Sources = going.Length == Rows.Length ? _prompt.Sources
                : [.. going.GroupBy(static row => row.Source).Select(static group => group.Key with { Entries = [.. group.Select(static row => row.Entry)] })],
            Claim = Answered?.Facts.Claim(Rule, place => _answered[place].Goes),
            Cost = cost,
            RunNow = RunNow
        };
    }

    private void Ask() => _ = Work.ObserveAsync(AskAsync(Rest));

    private async Task AskAsync(TimeSpan rest)
    {
        _question?.Cancel();
        if (_prompt.ReadFacts is not { } read || ReadSelection() is not { } selection)
        {
            _question = null;
            Accept(null);
            return;
        }

        await using var question = new ReadCancellation();
        _question = question;
        Changed?.Invoke();
        TransferAnswer? answer = null;
        try
        {
            await Task.Delay(rest, question.Token);
            answer = await read(selection, question.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The operation itself meets the same failure and reports it.
        }
        catch
        {
            if (_question == question)
                _question = null;
            throw;
        }
        if (_question != question)
            return;
        _question = null;
        Accept(answer);
    }

    /// <returns>Null while the destination or the filter is not valid.</returns>
    private TransferSelection? ReadSelection() =>
        HasInvalidFilter || _prompt.ReadDestination(Destination) is not TransferDestination.Input.Accepted accepted ? null
            : new(_prompt.Sources, accepted.Destination, Rule)
            {
                Filter = Mask, RelativeBase = KeepFolders ? _prompt.RelativeBase : null
            };

    private void Accept(TransferAnswer? answer)
    {
        _answer = answer;
        _answered = [];
        if (answer is { Facts.Entries: var entries })
        {
            // The answer keeps the order of the selection and lacks only the entries that the filter leaves out.
            var answered = ImmutableArray.CreateBuilder<TransferRow>(entries.Length);
            foreach (var row in Rows)
            {
                if (answered.Count < entries.Length && entries[answered.Count] is var entry &&
                    entry.Entry.Name == row.Name && entry.Folder == row.Source.Folder.Path)
                    answered.Add(row);
            }
            _answered = answered.ToImmutable();
        }
        Price();
    }

    /// <summary>Reads the answer again for the present rule and choices.</summary>
    private void Price()
    {
        var rule = FollowedRule;
        List<TransferRow> changed = [];
        // A destination that cannot be used has nothing to say about the entries.
        if (_answer is { Facts: { Refusal: null } facts })
        {
            var refusals = facts.Fit(rule, place => _answered[place].IsWanted);
            var next = 0;
            foreach (var row in Rows)
            {
                var isAnswered = next < _answered.Length && _answered[next] == row;
                var refusal = isAnswered ? refusals[next] : null;
                if (row.Show(isAnswered ? facts.Entries[next] : null, refusal, isLeftOut: !isAnswered, rule))
                    changed.Add(row);
                if (isAnswered)
                    next++;
            }
            // When nothing can go, the cost of what the person wants says why.
            EntryCost[] costs = [.. _answered.Where(static row => row.Goes).Select(static row => row.Cost!)];
            if (costs.Length == 0)
                costs = [.. _answered.Where(static row => row.IsWanted).Select(static row => row.Cost!)];
            Cost = costs.Length == 0 ? null : TransferCost.Of(costs, rule, Drive);
        }
        else
        {
            foreach (var row in Rows)
            {
                if (row.Show(null, refusal: null, isLeftOut: false, rule))
                    changed.Add(row);
            }
            Cost = null;
        }
        if (changed.Count != 0)
            RowsChanged?.Invoke(changed);
        Changed?.Invoke();
    }
}
