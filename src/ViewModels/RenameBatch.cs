using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

internal readonly record struct RenameSort(RenameSortKey Key, bool Descending);

internal readonly record struct RenameView(string NewName, RenameItemState State, RenameNote Note);

/// <summary>New names as one text, one per line, for the entries of the list in the order it had when the text was made.</summary>
internal sealed record RenameNames(ImmutableArray<RenameItem> Items, string Text);

/// <summary>The new names shown for one list of entries, in the list's order: what Rename submits.</summary>
internal sealed class RenamePlan
{
    internal RenamePlan(ImmutableArray<RenameItem> items, ImmutableArray<RenameName> names, ImmutableArray<RenameView> views)
    {
        Items = items;
        Names = names;
        Views = views;
        Changed = names.Count(static name => name is RenameName.Changed or RenameName.Numbered);
        Numbered = views.Count(static view => view.State == RenameItemState.Numbered);
        Invalid = views.Count(static view => view.State == RenameItemState.Invalid);
    }

    internal static RenamePlan Empty { get; } = new([], [], []);

    internal ImmutableArray<RenameItem> Items { get; }
    internal ImmutableArray<RenameName> Names { get; }
    internal ImmutableArray<RenameView> Views { get; }

    /// <summary>The entries that Rename submits.</summary>
    internal int Changed { get; }
    internal int Numbered { get; }
    internal int Invalid { get; }

    internal string Summary
    {
        get
        {
            var text = Items.Length == 1
                ? Changed == 1 ? Strings.Get("rename", "summary_one_changed") : Strings.Get("rename", "summary_one_kept")
                : Strings.FormatCount("rename", "summary_changed", Changed, Items.Length);
            if (Numbered != 0)
                text = Strings.Format("rename", "sentences", text, Strings.FormatCount("rename", "summary_numbered", Numbered));
            if (Invalid != 0)
                text = Strings.Format("rename", "sentences", text, Strings.FormatCount("rename", "summary_invalid", Invalid));
            return text;
        }
    }

    /// <summary>
    /// The rows the rule reads: each entry as it is on disk, or, for an entry that earlier steps named, that name in
    /// the folder it names. The lookup leaves out the names on disk of those entries, because Rename moves them away.
    /// </summary>
    internal static (ImmutableArray<RenameRow> Rows, RenameNameLookup Known) Sources(ImmutableArray<RenameItem> items,
        ImmutableDictionary<RenameItem, string> steps, RenameNameLookup known)
    {
        if (steps.IsEmpty)
            return (ImmutableArray.CreateRange(items, static item => item.Row), known);
        var rows = ImmutableArray.CreateBuilder<RenameRow>(items.Length);
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (!steps.TryGetValue(item, out var step))
            {
                rows.Add(item.Row);
                continue;
            }
            moved.Add(Path.Join(item.Row.Parent, item.OldName));
            var separator = step.LastIndexOf('\\');
            var entry = item.Row.Entry with { Name = step[(separator + 1)..] };
            rows.Add(separator < 0 ? item.Row with { Entry = entry }
                : item.Row with { Parent = Path.GetFullPath(Path.Join(item.Row.Parent, step[..separator])), Entry = entry });
        }
        return (rows.MoveToImmutable(), (directory, name) => !moved.Contains(Path.Join(directory, name)) && known(directory, name));
    }

    /// <summary>
    /// Joins the engine's preview with the earlier steps and the names the person typed. A typed name passes the
    /// checks of a typed name; one that another entry takes is numbered by the engine at Rename, which the row says.
    /// </summary>
    internal static RenamePlan Build(ImmutableArray<RenameItem> items, ImmutableArray<RenameRow> sources,
        ImmutableArray<RenameName> names, ImmutableDictionary<RenameItem, string> steps,
        ImmutableDictionary<RenameItem, string> edits, RenameNameLookup known, CancellationToken token)
    {
        var finals = names.ToBuilder();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vacated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, RenameNameError>? kept = null;
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
            if (steps.TryGetValue(item, out var step))
            {
                if (finals[index] is RenameName.Invalid { Error: var error })
                    (kept ??= [])[index] = error;
                finals[index] = Compose(item, sources[index].Parent, step, finals[index]);
            }
            if (edits.TryGetValue(item, out var typed))
                finals[index] = RenameBatch.ReadEdit(typed) is { } relative
                    ? relative == item.OldName ? new RenameName.Unchanged() : (RenameName)new RenameName.Changed(relative)
                    : new RenameName.Invalid(RenameNameError.InvalidPath);
            if (finals[index] is RenameName.Changed or RenameName.Numbered)
                vacated.Add(Path.Join(item.Row.Parent, item.OldName));
            if (!edits.ContainsKey(item) && TargetOf(finals[index]) is { } target)
                targets.Add(Path.Join(item.Row.Parent, target));
        }

        var views = ImmutableArray.CreateBuilder<RenameView>(items.Length);
        for (var index = 0; index < items.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[index];
            var name = finals[index];
            if (edits.ContainsKey(item) && name is RenameName.Changed { RelativePath: var relative })
            {
                var path = Path.Join(item.Row.Parent, relative);
                var inUse = !targets.Add(path) ||
                    known(Path.GetDirectoryName(path)!, Path.GetFileName(path)) && !vacated.Contains(path);
                views.Add(inUse
                    ? new(relative, RenameItemState.Numbered, new RenameNote.TypedInUse())
                    : new(relative, RenameItemState.Changed, new RenameNote.Typed()));
                continue;
            }
            if (kept is not null && kept.TryGetValue(index, out var error) && name is RenameName.Changed { RelativePath: var earlier })
            {
                views.Add(new(earlier, RenameItemState.Changed, new RenameNote.KeptStep(error)));
                continue;
            }
            views.Add(name switch
            {
                RenameName.Changed changed => new(changed.RelativePath, RenameItemState.Changed, new RenameNote.None()),
                RenameName.Numbered numbered => new(numbered.RelativePath, RenameItemState.Numbered,
                    new RenameNote.Numbered(numbered.RequestedPath)),
                RenameName.Invalid invalid => new(item.OldName, RenameItemState.Invalid, new RenameNote.Invalid(invalid.Error)),
                _ => new(item.OldName, RenameItemState.Unchanged, new RenameNote.Unchanged()),
            });
        }
        return new(items, finals.ToImmutable(), views.MoveToImmutable());
    }

    /// <summary>
    /// The rule's name for an entry that earlier steps named, as a path below the entry's folder on disk. A row the
    /// rule keeps, or cannot name, keeps the name of the step before.
    /// </summary>
    private static RenameName Compose(RenameItem item, string sourceParent, string step, RenameName name) => name switch
    {
        RenameName.Changed changed => Named(item, Below(item, sourceParent, changed.RelativePath)),
        RenameName.Numbered numbered => Named(item, Below(item, sourceParent, numbered.RelativePath)) is RenameName.Changed { RelativePath: var path }
            ? new RenameName.Numbered(path, Below(item, sourceParent, numbered.RequestedPath)) : new RenameName.Unchanged(),
        _ => Named(item, step),
    };

    private static RenameName Named(RenameItem item, string relative) =>
        relative == item.OldName ? new RenameName.Unchanged() : new RenameName.Changed(relative);

    private static string Below(RenameItem item, string sourceParent, string relative) => sourceParent == item.Row.Parent
        ? relative : Path.GetRelativePath(item.Row.Parent, Path.GetFullPath(Path.Join(sourceParent, relative)));

    private static string? TargetOf(RenameName name) => name switch
    {
        RenameName.Changed changed => changed.RelativePath,
        RenameName.Numbered numbered => numbered.RelativePath,
        _ => null
    };
}

/// <summary>
/// The Multi-Rename page's state: the captured entries in the list's order, the rule fields, the new name
/// each entry gets, the last batch that Undo reverses, and the saved renames and box histories. Names are
/// computed off the UI thread; a change cancels the older computation, and the names shown stay until the
/// new ones replace them.
/// </summary>
public sealed class RenameBatch : INotifyPropertyChanged
{
    // gozler-ui's work timings: a status shows after 300 ms, and the commands dim after 3 s,
    // so quick work never changes how the page looks.
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SlowDelay = TimeSpan.FromSeconds(3);
    private const int MaxPathLength = 32_767;
    private const long MaxNamesFileBytes = 16 * 1024 * 1024;

    private readonly Func<ImmutableArray<RenameRow>, ImmutableArray<RenameName>, Task<RenameReport?>> _rename;
    private readonly Func<RenameReport, string, Task<RenameReport?>> _undo;
    private readonly Func<string, Task<bool>> _confirmUndo;
    private readonly Func<Task<string?>> _readClipboard;
    private readonly Func<RenameRules, Task> _saveRules;
    // Completes once _rules holds what the file held; every change of the rules waits for it.
    private readonly Task _rulesRead;
    private RenameRules _rules = new();
    private string? _chosenSaved;

    private RenameFields _fields = RenameFields.Default;
    private ImmutableArray<RenameItem> _items = [];
    private ImmutableDictionary<RenameItem, string> _edits = ImmutableDictionary<RenameItem, string>.Empty;
    // The name each entry has after the earlier steps, as a path below its folder; an entry the steps left keeps its name.
    private ImmutableDictionary<RenameItem, string> _steps = ImmutableDictionary<RenameItem, string>.Empty;
    private int _step = 1;
    // Folder is the one folder the entries are in, or null when they are in several.
    private (int Entries, string? Folder, int Folders) _scope;
    private RenameNameLookup _known = static (_, _) => false;
    private RenameSort? _sort;
    private DateTimeOffset _opened = DateTimeOffset.Now;
    private DateTimeOffset _changed = DateTimeOffset.Now;
    private ImmutableDictionary<string, string> _variables = ImmutableDictionary<string, string>.Empty;
    private bool _allRenamed;
    private int _generation;

    private RenamePlan _plan = RenamePlan.Empty;
    private long _version;
    private long _shownVersion;
    private long _staleSince;
    private ReadCancellation? _request;
    private Task<bool> _pending = Task.FromResult(true);
    // The rules that did not parse, kept with the fields they were read from, which the status quotes.
    private (RenameRuleParse Parse, RenameFields Fields)? _ruleError;
    private Notice? _message;
    private bool _updating;

    private LastBatch? _lastBatch;
    private bool _running;
    private bool _changedWhileRunning;
    private BatchRun? _busyRun;
    private bool _busy;
    private bool _closed;

    internal RenameBatch(Func<ImmutableArray<RenameRow>, ImmutableArray<RenameName>, Task<RenameReport?>> rename,
        Func<RenameReport, string, Task<RenameReport?>> undo, Func<string, Task<bool>> confirmUndo, Func<Task<string?>> readClipboard,
        Task<RenameRules> loadingRules, Func<RenameRules, Task> saveRules)
    {
        _rename = rename;
        _undo = undo;
        _confirmUndo = confirmUndo;
        _readClipboard = readClipboard;
        _saveRules = saveRules;
        _rulesRead = ReadRulesAsync(loadingRules);
        _ = Work.ObserveAsync(_rulesRead);
        Rename = new(() => _ = Work.ObserveAsync(RenameAsync()),
            () => !_busy && _ruleError is null && _plan.Changed != 0);
        NextStep = new(() => _ = Work.ObserveAsync(NextStepAsync()),
            () => !_busy && _ruleError is null && _plan.Changed != 0);
        Undo = new(() => _ = Work.ObserveAsync(UndoAsync()), () => !_busy && _lastBatch is not null);
        Reset = new(ResetFields, () => !_busy && (_fields != RenameFields.Default || !_edits.IsEmpty || !_steps.IsEmpty));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised before the person's command takes rows out of the list, so the table removes them at once.</summary>
    internal event Action<IReadOnlyList<RenameItem>>? Releasing;

    public OperationCommand Rename { get; }

    /// <summary>Makes the new names shown the names the next rule reads, and sets the rules to their defaults. Nothing on disk changes.</summary>
    public OperationCommand NextStep { get; }
    public OperationCommand Undo { get; }
    public OperationCommand Reset { get; }

    /// <summary>The saved renames' names, in the order the Saved renames box lists them.</summary>
    internal ImmutableArray<string> SavedNames => _rules.Saved.Select(static saved => saved.Name).ToImmutableArray();

    /// <summary>The saved rename chosen last, which Delete removes; null after (Default) or Reset.</summary>
    internal string? ChosenSaved => _chosenSaved;

    public bool CanDeleteSaved => _chosenSaved is not null;

    internal ImmutableArray<string> NameHistory => _rules.NameMasks;
    internal ImmutableArray<string> ExtensionHistory => _rules.ExtensionMasks;
    internal ImmutableArray<string> SearchHistory => _rules.Searches;
    internal ImmutableArray<string> ReplaceHistory => _rules.Replacements;

    /// <summary>The entries in the list's order, which is the counter's order.</summary>
    public IReadOnlyList<RenameItem> Rows => _items;

    /// <summary>Changes when <see cref="Rows"/> holds another capture; a change without it is a new order or fewer rows.</summary>
    internal long ListVersion { get; private set; }

    public string NameMask
    {
        get => _fields.Name;
        set => Change(_fields with { Name = value }, nameof(NameMask));
    }

    public string ExtensionMask
    {
        get => _fields.Extension;
        set => Change(_fields with { Extension = value }, nameof(ExtensionMask));
    }

    public string SearchFor
    {
        get => _fields.Search;
        set => Change(_fields with { Search = value }, nameof(SearchFor));
    }

    public string ReplaceWith
    {
        get => _fields.Replacement;
        set => Change(_fields with { Replacement = value }, nameof(ReplaceWith));
    }

    public bool MatchCase
    {
        get => _fields.MatchCase;
        set => Change(_fields with { MatchCase = value }, nameof(MatchCase));
    }

    public bool FirstOnly
    {
        get => _fields.FirstOnly;
        set => Change(_fields with { FirstOnly = value }, nameof(FirstOnly));
    }

    public bool IncludeExtension
    {
        get => _fields.IncludeExtension;
        set => Change(_fields with { IncludeExtension = value }, nameof(IncludeExtension));
    }

    public bool RegularExpression
    {
        get => _fields.RegularExpression;
        set => Change(_fields with { RegularExpression = value }, nameof(RegularExpression));
    }

    public bool WholeName
    {
        get => _fields.WholeName;
        set => Change(_fields with { WholeName = value }, nameof(WholeName));
    }

    /// <summary>The case choices in the order the Case box lists them.</summary>
    internal static ImmutableArray<RenameCase> Cases { get; } =
        [RenameCase.Unchanged, RenameCase.Lower, RenameCase.Upper, RenameCase.FirstLetter, RenameCase.EachWord, RenameCase.Title];

    public int CaseIndex
    {
        get => Cases.IndexOf(_fields.Case);
        set
        {
            if (value >= 0 && value < Cases.Length)
                Change(_fields with { Case = Cases[value] }, nameof(CaseIndex));
        }
    }

    public double CounterStart
    {
        get => _fields.Start;
        set
        {
            if (double.IsFinite(value))
                Change(_fields with { Start = (long)Math.Round(value) }, nameof(CounterStart));
        }
    }

    public double CounterStep
    {
        get => _fields.Step;
        set
        {
            if (double.IsFinite(value))
                Change(_fields with { Step = (long)Math.Round(value) }, nameof(CounterStep));
        }
    }

    /// <summary>The Digits box lists 1 to 10, then Auto, which takes the digits of the largest value.</summary>
    public int DigitsIndex
    {
        get => _fields.Digits is { } digits ? digits - 1 : 10;
        set
        {
            if (value is >= 0 and <= 10)
                Change(_fields with { Digits = value == 10 ? null : value + 1 }, nameof(DigitsIndex));
        }
    }

    public string Status => _busyRun switch
    {
        BatchRun.Rename => Strings.Get("rename", "renaming"),
        BatchRun.Undo => Strings.Get("rename", "undoing"),
        _ => _updating ? Strings.Get("rename", "updating")
            : _ruleError is { } error ? Describe(error.Parse, error.Fields)
            : _message is { } message ? Describe(message)
            : _items.IsEmpty || _shownVersion == 0 ? string.Empty
            : _step > 1 ? Strings.Format("rename", "step", _step, _plan.Summary) : _plan.Summary
    };

    /// <summary>What the list holds, such as "12 entries from D:\Photos" or "40 entries from 3 folders".</summary>
    public string Scope => _scope.Entries == 0 ? string.Empty
        : _scope.Folder is { } folder ? Strings.FormatCount("rename", "scope", _scope.Entries, folder)
        : Strings.FormatCount("rename", "scope_folders", _scope.Entries, _scope.Folders);

    public bool IsStatusError => _busyRun is null && !_updating && _ruleError is not null;

    public string EmptyTitle => _allRenamed ? Strings.Get("rename", "all_renamed") : Strings.Get("rename", "nothing_to_rename");

    public string EmptyDetail => _allRenamed ? string.Empty : Strings.Get("rename", "empty_detail");

    internal bool IsEdited(RenameItem item) => _edits.ContainsKey(item);

    /// <summary>Lists the captured entries in the order they had. The rule fields stay as the person left them.</summary>
    internal void Open(RenameDraft draft)
    {
        if (_closed)
            return;
        _generation++;
        SetAllRenamed(false);
        var items = ImmutableArray.CreateBuilder<RenameItem>(draft.Rows.Length);
        for (var index = 0; index < draft.Rows.Length; index++)
            items.Add(new RenameItem(draft.Rows[index], index));
        _items = items.MoveToImmutable();
        _known = draft.Known;
        _edits = ImmutableDictionary<RenameItem, string>.Empty;
        _steps = ImmutableDictionary<RenameItem, string>.Empty;
        _step = 1;
        _sort = null;
        _opened = DateTimeOffset.Now;
        _variables = ReadVariables();
        _plan = RenamePlan.Empty;
        ListVersion++;
        ShowScope();
        Raise(nameof(Rows));
        Refresh();
    }

    /// <summary>Orders the list by a column, or by the capture's order for null, which numbers the counter again.</summary>
    internal async Task SortAsync(RenameSort? sort)
    {
        if (_closed || sort == _sort)
            return;
        _sort = sort;
        var items = _items;
        var sorted = await Task.Run(() => Order(items, sort));
        if (_closed || _sort != sort || items != _items)
            return;
        _items = sorted;
        Raise(nameof(Rows));
        Refresh();
    }

    /// <summary>Takes entries out of the list. Nothing on disk changes.</summary>
    internal void Remove(IReadOnlyList<RenameItem> removed)
    {
        if (_running || removed.Count == 0)
            return;
        var gone = removed.ToHashSet();
        Releasing?.Invoke(removed);
        _items = _items.RemoveAll(gone.Contains);
        _edits = _edits.RemoveRange(removed);
        _steps = _steps.RemoveRange(removed);
        SetAllRenamed(false);
        ShowScope();
        Raise(nameof(Rows));
        Refresh();
    }

    internal bool CanMove(RenameItem item, int offset)
    {
        var from = _items.IndexOf(item);
        return !_running && from >= 0 && from + offset >= 0 && from + offset < _items.Length;
    }

    /// <summary>
    /// Moves one entry up or down the list, which changes the counter's order. The list keeps this order until a column
    /// sorts it.
    /// </summary>
    internal void Move(RenameItem item, int offset)
    {
        if (!CanMove(item, offset))
            return;
        var from = _items.IndexOf(item);
        var items = _items.ToBuilder();
        (items[from], items[from + offset]) = (items[from + offset], items[from]);
        _items = items.ToImmutable();
        _sort = null;
        Raise(nameof(Rows));
        Refresh();
    }

    /// <summary>Gives every entry, in the list's order, the name on its line, as names the person typed.</summary>
    /// <returns>False when nothing was given: the count of names differs from the count of entries, which the status line says, or the list changed.</returns>
    internal async Task<bool> SetNamesAsync(RenameNames names, string text)
    {
        var count = CountNames(text);
        if (count != names.Items.Length)
        {
            _message = new NamesMismatch(count, names.Items.Length);
            RaiseStatus();
            return false;
        }
        var edits = await Task.Run(() =>
        {
            var lines = SplitNames(text, count);
            var typed = ImmutableDictionary.CreateBuilder<RenameItem, string>();
            for (var index = 0; index < lines.Length; index++)
                typed[names.Items[index]] = lines[index];
            return typed.ToImmutable();
        });
        if (_closed || _running || names.Items != _items)
        {
            _message = new NamesListChanged();
            RaiseStatus();
            return false;
        }
        _edits = edits;
        Refresh();
        return true;
    }

    /// <summary>The new names shown, one per line in the list's order, once they belong to the rules shown.</summary>
    /// <returns>Null while a batch runs or when the list is empty.</returns>
    internal async Task<RenameNames?> ReadNamesAsync()
    {
        if (_running || _closed || _items.IsEmpty || !await WaitForNamesAsync())
            return null;
        var plan = _plan;
        var text = await Task.Run(() => string.Join("\r\n", plan.Views.Select(static view => view.NewName)));
        return plan.Items == _items ? new RenameNames(plan.Items, text) : null;
    }

    /// <summary>Reads a text file of names, as the Viewer decodes text. A file that can't be read gives null, and the status line says why.</summary>
    internal async Task<RenameNames?> ReadNamesFileAsync(string path)
    {
        var items = _items;
        NamesProblem problem;
        string? detail = null;
        try
        {
            await using var file = await ViewerFile.OpenAsync(path);
            if (file.Length > MaxNamesFileBytes)
                problem = NamesProblem.TooLarge;
            else if (file.Format.Mode == ViewerMode.Hex)
                problem = NamesProblem.NotText;
            else
            {
                switch (await file.ReadCopyAsync(ViewerMode.Text))
                {
                    case ViewerCopy.Ready { Text: var text }:
                        return new RenameNames(items, text);
                    case ViewerCopy.TooLarge:
                        problem = NamesProblem.TooLarge;
                        break;
                    default:
                        problem = NamesProblem.Changed;
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            problem = NamesProblem.Unreadable;
            detail = error.Message.TrimEnd('.');
        }
        if (!_closed)
        {
            _message = new NamesUnreadable(Path.GetFileName(path), problem, detail);
            RaiseStatus();
        }
        return null;
    }

    /// <summary>The count of names in the text: one per line, without the empty lines at its end.</summary>
    internal static int CountNames(string text)
    {
        var end = text.Length;
        while (end > 0 && text[end - 1] is '\r' or '\n')
            end--;
        if (end == 0)
            return 0;
        var lines = text.AsSpan(0, end);
        var count = 1;
        for (var at = lines.IndexOfAny('\r', '\n'); at >= 0; at = lines.IndexOfAny('\r', '\n'))
        {
            count++;
            var next = lines[at] == '\r' && at + 1 < lines.Length && lines[at + 1] == '\n' ? at + 2 : at + 1;
            lines = lines[next..];
        }
        return count;
    }

    /// <returns>What keeps the names from being used, such as "12 names for 14 entries.", or null when the counts agree.</returns>
    internal static string? DescribeNameCount(int names, int entries) => names == entries ? null :
        Strings.Format("rename", "name_count", Strings.FormatCount("rename", "names", names),
            Strings.FormatCount("rename", "entries", entries));

    private static string[] SplitNames(string text, int count)
    {
        var lines = new string[count];
        var rest = text.AsSpan();
        for (var index = 0; index < count; index++)
        {
            var at = rest.IndexOfAny('\r', '\n');
            lines[index] = (at < 0 ? rest : rest[..at]).ToString();
            rest = at < 0 ? ReadOnlySpan<char>.Empty
                : rest[(rest[at] == '\r' && at + 1 < rest.Length && rest[at + 1] == '\n' ? at + 2 : at + 1)..];
        }
        return lines;
    }

    /// <summary>Takes one text out of one box's history and keeps the file.</summary>
    internal async Task ForgetAsync(RenameField box, string text)
    {
        await _rulesRead;
        var forgotten = _rules.Forget(box, text);
        if (_closed || forgotten.HoldsSameHistories(_rules))
            return;
        _rules = forgotten;
        RaiseHistories();
        await StoreRulesAsync();
    }

    /// <summary>Gives one entry the name the person typed, or returns it to the rule's name for null.</summary>
    internal void SetEdit(RenameItem item, string? typed)
    {
        if (_running || !_items.Contains(item))
            return;
        var edits = typed is null ? _edits.Remove(item) : _edits.SetItem(item, typed);
        if (edits == _edits)
            return;
        _edits = edits;
        Refresh();
    }

    /// <returns>The typed name as a path below the entry's folder, or null when it cannot be a name.</returns>
    internal static string? ReadEdit(string typed)
    {
        var relative = typed.TrimEnd('\\');
        if (relative.Length is 0 or > MaxPathLength || relative.StartsWith('\\'))
            return null;
        foreach (var part in relative.Split('\\'))
        {
            if (!EntryEdits.IsValidName(part))
                return null;
        }
        return relative;
    }

    internal Task CloseAsync()
    {
        _closed = true;
        _version++;
        _request?.Cancel();
        return Task.CompletedTask;
    }

    private void Change(RenameFields fields, string property)
    {
        if (_closed || fields == _fields)
            return;
        _fields = fields;
        _changed = DateTimeOffset.Now;
        Raise(property);
        Refresh();
    }

    private void ResetFields()
    {
        if (_running)
            return;
        _edits = ImmutableDictionary<RenameItem, string>.Empty;
        _steps = ImmutableDictionary<RenameItem, string>.Empty;
        _step = 1;
        SetChosenSaved(null);
        SetFields(RenameFields.Default);
    }

    /// <summary>
    /// Fills the fields from a saved rename, or with the defaults for null, as Total Commander's list does. Names
    /// typed in the list stay.
    /// </summary>
    internal void ApplySaved(string? name)
    {
        if (_closed || _running)
            return;
        if (name is null)
        {
            SetChosenSaved(null);
            SetFields(RenameFields.Default);
        }
        else if (_rules.Find(name) is { } saved)
        {
            SetChosenSaved(saved.Name);
            SetFields(saved.Fields);
        }
    }

    internal bool IsSaved(string name) => _rules.Find(name) is not null;

    /// <summary>Saves the fields under the name, in place of a saved rename of that name, and keeps the file.</summary>
    internal async Task SaveRulesAsync(string name)
    {
        await _rulesRead;
        if (_closed)
            return;
        _rules = _rules.Save(name, _fields);
        SetChosenSaved(_rules.Find(name)?.Name);
        Raise(nameof(SavedNames));
        await StoreRulesAsync();
    }

    /// <summary>Deletes the saved rename chosen last.</summary>
    internal async Task DeleteSavedAsync()
    {
        await _rulesRead;
        if (_closed || _chosenSaved is not { } name)
            return;
        _rules = _rules.Delete(name);
        SetChosenSaved(null);
        Raise(nameof(SavedNames));
        await StoreRulesAsync();
    }

    private async Task ReadRulesAsync(Task<RenameRules> loading)
    {
        var loaded = await loading;
        if (_closed)
            return;
        _rules = loaded;
        Raise(nameof(SavedNames));
        RaiseHistories();
    }

    private async Task RememberAsync(RenameFields fields)
    {
        await _rulesRead;
        var remembered = _rules.Remember(fields);
        if (_closed || remembered.HoldsSameHistories(_rules))
            return;
        _rules = remembered;
        RaiseHistories();
        await StoreRulesAsync();
    }

    /// <summary>The rules apply in this session even when the file can't hold them; the status line says so.</summary>
    private async Task StoreRulesAsync()
    {
        try
        {
            await _saveRules(_rules);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_closed)
                return;
            _message = new RulesUnsaved(error.Message);
            RaiseStatus();
        }
    }

    private void SetFields(RenameFields fields)
    {
        _fields = fields;
        _changed = DateTimeOffset.Now;
        foreach (var property in new[] { nameof(NameMask), nameof(ExtensionMask), nameof(SearchFor), nameof(ReplaceWith),
            nameof(MatchCase), nameof(FirstOnly), nameof(IncludeExtension), nameof(RegularExpression), nameof(WholeName),
            nameof(CaseIndex), nameof(CounterStart), nameof(CounterStep), nameof(DigitsIndex) })
            Raise(property);
        Refresh();
    }

    private void SetChosenSaved(string? name)
    {
        if (name == _chosenSaved)
            return;
        _chosenSaved = name;
        Raise(nameof(ChosenSaved));
        Raise(nameof(CanDeleteSaved));
    }

    private void RaiseHistories()
    {
        Raise(nameof(NameHistory));
        Raise(nameof(ExtensionHistory));
        Raise(nameof(SearchHistory));
        Raise(nameof(ReplaceHistory));
    }

    /// <summary>Marks the names shown as out of date and computes them again, unless a batch runs.</summary>
    private void Refresh()
    {
        if (_shownVersion == _version)
            _staleSince = Environment.TickCount64;
        _version++;
        _message = null;
        if (_running)
        {
            _changedWhileRunning = true;
            return;
        }
        if (_items.IsEmpty)
        {
            _request?.Cancel();
            Show(RenamePlan.Empty, _version);
            return;
        }
        _pending = PreviewAsync(_version);
        _ = Work.ObserveAsync(_pending);
    }

    /// <returns>True when the names of this version show.</returns>
    private async Task<bool> PreviewAsync(long version)
    {
        var previous = _request;
        await using var request = new ReadCancellation();
        _request = request;
        previous?.Cancel();
        var token = request.Token;
        _ = Work.ObserveAsync(ShowUpdatingAsync(version, token));

        var fields = _fields;
        var items = _items;
        var edits = _edits;
        var steps = _steps;
        var known = _known;
        try
        {
            var parse = await RenameRule.ParseAsync(fields.Masks, fields.Counter, fields.Transform, token);
            if (version != _version)
                return false;
            if (parse is not RenameRuleParse.Ready { Rule: var rule })
            {
                _ruleError = (parse, fields);
                _updating = false;
                RaiseStatus();
                RefreshCommands();
                return false;
            }

            var clipboard = rule.UsesClipboard ? await _readClipboard() : null;
            if (version != _version)
                return false;
            var context = new RenameContext(_opened, _changed, CultureInfo.CurrentCulture)
            {
                Clipboard = clipboard,
                Variables = _variables,
            };
            var (sources, lookup) = await Task.Run(() => RenamePlan.Sources(items, steps, known), token);
            var names = await rule.PreviewAsync(sources, context, lookup, token);
            var plan = await Task.Run(() => RenamePlan.Build(items, sources, names, steps, edits, lookup, token), token);
            if (version != _version)
                return false;
            Show(plan, version);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_request, request))
                _request = null;
        }
    }

    private void Show(RenamePlan plan, long version)
    {
        _plan = plan;
        _shownVersion = version;
        _ruleError = null;
        _updating = false;
        for (var index = 0; index < plan.Items.Length; index++)
        {
            var view = plan.Views[index];
            plan.Items[index].Show(view.NewName, view.State, view.Note);
        }
        RaiseStatus();
        RefreshCommands();
    }

    /// <summary>Says "Updating names…" once the names have been out of date for <see cref="BusyDelay"/>, so typing on keeps what shows.</summary>
    private async Task ShowUpdatingAsync(long version, CancellationToken token)
    {
        var waited = TimeSpan.FromMilliseconds(Environment.TickCount64 - _staleSince);
        try
        {
            if (waited < BusyDelay)
                await Task.Delay(BusyDelay - waited, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (token.IsCancellationRequested || version != _version || _shownVersion == _version || _updating)
            return;
        _updating = true;
        RaiseStatus();
    }

    /// <summary>Enter can arrive before the names of the last keystroke; a command that acts on the names waits for them.</summary>
    /// <returns>False when the names cannot be shown, or a batch started or the page closed meanwhile.</returns>
    private async Task<bool> WaitForNamesAsync()
    {
        while (_shownVersion != _version)
        {
            var pending = _pending;
            if (!await pending && ReferenceEquals(pending, _pending))
                return false;
            if (_running || _closed)
                return false;
        }
        return true;
    }

    private async Task NextStepAsync()
    {
        if (_running || _closed || !await WaitForNamesAsync() || _ruleError is not null || _plan.Changed == 0)
            return;
        var plan = _plan;
        var steps = _steps.ToBuilder();
        for (var index = 0; index < plan.Items.Length; index++)
        {
            switch (plan.Names[index])
            {
                case RenameName.Changed { RelativePath: var path }:
                    steps[plan.Items[index]] = path;
                    break;
                case RenameName.Numbered { RelativePath: var path }:
                    steps[plan.Items[index]] = path;
                    break;
                case RenameName.Unchanged:
                    steps.Remove(plan.Items[index]);
                    break;
            }
        }
        _steps = steps.ToImmutable();
        _step++;
        _edits = ImmutableDictionary<RenameItem, string>.Empty;
        SetChosenSaved(null);
        SetFields(RenameFields.Default);
    }

    private async Task RenameAsync()
    {
        if (_running || _closed || !await WaitForNamesAsync())
            return;
        if (_ruleError is not null || _plan.Changed == 0)
            return;

        var plan = _plan;
        var generation = _generation;
        _ = Work.ObserveAsync(RememberAsync(_fields));
        var report = await RunAsync(BatchRun.Rename,
            () => _rename(ImmutableArray.CreateRange(plan.Items, static item => item.Row), plan.Names));
        if (_closed || report is null)
            return;
        ShowReport(plan, report, generation);
        if (_changedWhileRunning)
            Refresh();
    }

    /// <summary>
    /// Renamed entries leave the list. An entry that failed stays with the name it had, so Rename tries it
    /// again and the counter does not number it again; a change of a field computes its name again.
    /// </summary>
    private void ShowReport(RenamePlan plan, RenameReport report, int generation)
    {
        var renamed = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Renamed);
        if (report.CanUndo)
        {
            _lastBatch = new(report, plan.Items[0].Row.Parent, renamed, OnlyRenamed(plan, report, renamed));
        }

        var failed = 0;
        if (generation == _generation)
        {
            var items = ImmutableArray.CreateBuilder<RenameItem>();
            var names = ImmutableArray.CreateBuilder<RenameName>();
            var views = ImmutableArray.CreateBuilder<RenameView>();
            List<RenameItem> gone = [];
            for (var index = 0; index < plan.Items.Length; index++)
            {
                var item = plan.Items[index];
                var view = plan.Views[index];
                var name = plan.Names[index];
                switch (report.Outcomes[index])
                {
                    case RenameOutcome.Renamed:
                        gone.Add(item);
                        continue;
                    case RenameOutcome.Failed failure:
                        failed++;
                        view = view with { State = RenameItemState.Failed, Note = new RenameNote.Failed(failure.Outcome) };
                        break;
                    case RenameOutcome.NotStarted:
                        failed++;
                        view = view with { State = RenameItemState.Failed, Note = new RenameNote.NotStarted() };
                        break;
                    case RenameOutcome.Duplicate:
                        name = new RenameName.Unchanged();
                        view = new(item.OldName, RenameItemState.Invalid, new RenameNote.Duplicate());
                        break;
                }
                items.Add(item);
                names.Add(name);
                views.Add(view);
            }
            if (gone.Count != 0)
                Releasing?.Invoke(gone);
            _items = items.ToImmutable();
            _edits = _edits.RemoveRange(gone);
            // Rename ends the steps. A row that failed keeps the whole name it was given, so Rename tries it again.
            _steps = ImmutableDictionary<RenameItem, string>.Empty;
            _step = 1;
            SetAllRenamed(_items.IsEmpty);
            ShowScope();
            _version++;
            Show(new RenamePlan(_items, names.ToImmutable(), views.ToImmutable()), _version);
            Raise(nameof(Rows));
        }
        else
            failed = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Failed or RenameOutcome.NotStarted);

        _message = new RenameDone(renamed, failed);
        RaiseStatus();
        RefreshCommands();
    }

    /// <returns>The old and new name of the one entry renamed, or null when the batch renamed another count.</returns>
    private static (string From, string To)? OnlyRenamed(RenamePlan plan, RenameReport report, int renamed)
    {
        if (renamed != 1)
            return null;
        for (var index = 0; ; index++)
        {
            if (report.Outcomes[index] is RenameOutcome.Renamed { RelativePath: var to })
                return (plan.Items[index].OldName, to);
        }
    }

    private static string UndoQuestion(LastBatch batch) => batch.Only is { } only
        ? Strings.Format("rename", "undo_entry_question", only.From, only.To)
        : Strings.Format("rename", "undo_batch_question", batch.Renamed);

    private async Task UndoAsync()
    {
        if (_running || _closed || _lastBatch is not { } batch)
            return;
        if (!await _confirmUndo(UndoQuestion(batch)) || _running || _closed || !ReferenceEquals(batch, _lastBatch))
            return;

        var report = await RunAsync(BatchRun.Undo, () => _undo(batch.Report, batch.Folder));
        if (_closed || report is null)
            return;
        // Only the last batch is kept, and an Undo is not kept itself.
        _lastBatch = null;
        var undone = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Renamed);
        var failed = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Failed or RenameOutcome.NotStarted);
        _message = new UndoDone(undone, failed);
        RaiseStatus();
        RefreshCommands();
        if (_changedWhileRunning)
            Refresh();
    }

    /// <summary>Runs one batch. Changes meanwhile wait for its end, and the page dims only for a slow batch.</summary>
    private async Task<RenameReport?> RunAsync(BatchRun kind, Func<Task<RenameReport?>> run)
    {
        _running = true;
        _changedWhileRunning = false;
        using var ended = new CancellationTokenSource();
        _ = Work.ObserveAsync(ShowBusyAsync(kind, ended.Token));
        try
        {
            return await run();
        }
        finally
        {
            ended.Cancel();
            _running = false;
            _busyRun = null;
            _busy = false;
            RaiseStatus();
            RefreshCommands();
        }
    }

    private async Task ShowBusyAsync(BatchRun kind, CancellationToken ended)
    {
        try
        {
            await Task.Delay(BusyDelay, ended);
            if (ended.IsCancellationRequested)
                return;
            _busyRun = kind;
            RaiseStatus();
            await Task.Delay(SlowDelay - BusyDelay, ended);
            if (ended.IsCancellationRequested)
                return;
            _busy = true;
            RefreshCommands();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static ImmutableArray<RenameItem> Order(ImmutableArray<RenameItem> items, RenameSort? sort)
    {
        var sorted = items.ToArray();
        Comparison<RenameItem> compare = sort?.Key switch
        {
            null => static (_, _) => 0,
            RenameSortKey.Extension => static (a, b) => Text(a.Extension, b.Extension) is var c and not 0 ? c : Text(a.OldName, b.OldName),
            RenameSortKey.Size => static (a, b) => Nullable.Compare(a.Row.Entry.Size, b.Row.Entry.Size),
            RenameSortKey.Modified => static (a, b) => Nullable.Compare(a.Row.Entry.Modified, b.Row.Entry.Modified),
            RenameSortKey.Location => static (a, b) => Text(a.Location, b.Location) is var c and not 0 ? c : Text(a.OldName, b.OldName),
            _ => static (a, b) => Text(a.OldName, b.OldName),
        };
        var descending = sort?.Descending == true;
        // Array.Sort is not stable, so the capture's order breaks ties.
        Array.Sort(sorted, (a, b) => (descending ? compare(b, a) : compare(a, b)) is var c and not 0 ? c : a.Position.CompareTo(b.Position));
        return ImmutableArray.Create(sorted);

        static int Text(string a, string b) => StringComparer.CurrentCultureIgnoreCase.Compare(a, b);
    }

    private static ImmutableDictionary<string, string> ReadVariables()
    {
        var variables = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            if (variable is { Key: string key, Value: string value })
                variables[key] = value;
        }
        return variables.ToImmutable();
    }

    // The reason of an invalid expression is the engine's own text, which follows the translated sentence.
    private static string Describe(RenameRuleParse parse, RenameFields fields) => parse switch
    {
        RenameRuleParse.Invalid { Error: RenameMaskError.Unclosed } => Strings.Get("rename", "mask_unclosed"),
        RenameRuleParse.Invalid { Error: RenameMaskError.Unknown } invalid =>
            Strings.Format("rename", "mask_unknown", Excerpt(invalid, fields)),
        RenameRuleParse.Invalid { Field: RenameField.Extension } => Strings.Get("rename", "extension_mask_too_long"),
        RenameRuleParse.Invalid => Strings.Get("rename", "name_mask_too_long"),
        RenameRuleParse.InvalidExpression { Field: RenameField.Replacement } expression =>
            Strings.Format("rename", "replace_invalid", expression.Reason),
        RenameRuleParse.InvalidExpression expression => Strings.Format("rename", "search_invalid", expression.Reason),
        _ => string.Empty
    };

    private static string Describe(Notice notice) => notice switch
    {
        NamesMismatch mismatch => DescribeNameCount(mismatch.Names, mismatch.Entries) ?? string.Empty,
        NamesListChanged => Strings.Get("rename", "names_list_changed"),
        NamesUnreadable { Problem: NamesProblem.TooLarge } unreadable => Strings.Format("rename", "names_too_large", unreadable.File),
        NamesUnreadable { Problem: NamesProblem.NotText } unreadable => Strings.Format("rename", "names_not_text", unreadable.File),
        NamesUnreadable { Problem: NamesProblem.Changed } unreadable => Strings.Format("rename", "names_changed", unreadable.File),
        NamesUnreadable unreadable => Strings.Format("rename", "names_unreadable", unreadable.File, unreadable.Detail),
        RulesUnsaved unsaved => Strings.Format("rename", "rules_unsaved", unsaved.Detail),
        RenameDone { Failed: 0 } done => Strings.FormatCount("rename", "renamed", done.Renamed),
        RenameDone done => Strings.Format("rename", "sentences", Strings.FormatCount("rename", "renamed", done.Renamed),
            Strings.FormatCount("rename", "not_renamed", done.Failed)),
        UndoDone { Failed: 0 } done => Strings.FormatCount("rename", "undone", done.Undone),
        UndoDone done => Strings.Format("rename", "sentences", Strings.FormatCount("rename", "undone", done.Undone),
            Strings.FormatCount("rename", "not_undone", done.Failed)),
        _ => string.Empty
    };

    private static string Excerpt(RenameRuleParse.Invalid invalid, RenameFields fields)
    {
        var mask = invalid.Field == RenameField.Extension ? fields.Extension : fields.Name;
        var start = Math.Clamp(invalid.Offset, 0, mask.Length);
        return mask.Substring(start, Math.Clamp(invalid.Length, 0, mask.Length - start));
    }

    private void SetAllRenamed(bool allRenamed)
    {
        if (allRenamed == _allRenamed)
            return;
        _allRenamed = allRenamed;
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyDetail));
    }

    private void ShowScope()
    {
        (int Entries, string? Folder, int Folders) scope = default;
        if (!_items.IsEmpty)
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _items)
                folders.Add(item.Row.Parent);
            scope = (_items.Length, folders.Count == 1 ? _items[0].Row.Parent : null, folders.Count);
        }
        if (scope == _scope)
            return;
        _scope = scope;
        Raise(nameof(Scope));
    }

    private void RefreshCommands()
    {
        Rename.Refresh();
        NextStep.Refresh();
        Undo.Refresh();
        Reset.Refresh();
    }

    private void RaiseStatus()
    {
        Raise(nameof(Status));
        Raise(nameof(IsStatusError));
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new(property));

    /// <summary>Announces the page's words and the rows' words again after a change of language. No name is computed again.</summary>
    internal void RefreshText()
    {
        Raise(nameof(Status));
        Raise(nameof(Scope));
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyDetail));
        foreach (var item in _items)
            item.RefreshText();
    }

    /// <summary>The batch Undo reverses, the folder its operation names, and what Undo's question names.</summary>
    /// <param name="Only">The old and new name of the one entry renamed; null when the batch renamed another count.</param>
    private sealed record LastBatch(RenameReport Report, string Folder, int Renamed, (string From, string To)? Only);

    private enum BatchRun { Rename, Undo }

    private enum NamesProblem { TooLarge, NotText, Changed, Unreadable }

    /// <summary>The last result the status line shows, until the names are computed again.</summary>
    private abstract record Notice;
    private sealed record NamesMismatch(int Names, int Entries) : Notice;
    private sealed record NamesListChanged : Notice;
    /// <param name="Detail">The reason Windows gave, for <see cref="NamesProblem.Unreadable"/>.</param>
    private sealed record NamesUnreadable(string File, NamesProblem Problem, string? Detail) : Notice;
    private sealed record RulesUnsaved(string Detail) : Notice;
    private sealed record RenameDone(int Renamed, int Failed) : Notice;
    private sealed record UndoDone(int Undone, int Failed) : Notice;
}
