using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

internal readonly record struct RenameSort(RenameSortKey Key, bool Descending);

internal readonly record struct RenameView(string NewName, RenameItemState State, string StateText);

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
                ? Changed == 1 ? "The entry gets a new name." : "The entry keeps its name."
                : $"{Changed:N0} of {Items.Length:N0} entries {(Changed == 1 ? "gets" : "get")} a new name.";
            if (Numbered != 0)
                text += Numbered == 1 ? " 1 is numbered." : $" {Numbered:N0} are numbered.";
            if (Invalid != 0)
                text += Invalid == 1 ? " 1 can't be renamed." : $" {Invalid:N0} can't be renamed.";
            return text;
        }
    }

    /// <summary>
    /// Joins the engine's preview with the names the person typed. A typed name passes the checks of a
    /// typed name; one that another entry takes is numbered by the engine at Rename, which the row says.
    /// </summary>
    internal static RenamePlan Build(ImmutableArray<RenameItem> items, ImmutableArray<RenameName> names,
        ImmutableDictionary<RenameItem, string> edits, RenameNameLookup known, CancellationToken token)
    {
        var finals = names.ToBuilder();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vacated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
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
                    ? new(relative, RenameItemState.Numbered, "Typed. The name is in use, so it gets a number")
                    : new(relative, RenameItemState.Changed, "Typed"));
                continue;
            }
            views.Add(name switch
            {
                RenameName.Changed changed => new(changed.RelativePath, RenameItemState.Changed, string.Empty),
                RenameName.Numbered numbered => new(numbered.RelativePath, RenameItemState.Numbered,
                    $"Numbered: {numbered.RequestedPath} is in use"),
                RenameName.Invalid invalid => new(item.OldName, RenameItemState.Invalid, Describe(invalid.Error)),
                _ => new(item.OldName, RenameItemState.Unchanged, "No change"),
            });
        }
        return new(items, finals.ToImmutable(), views.MoveToImmutable());
    }

    private static string? TargetOf(RenameName name) => name switch
    {
        RenameName.Changed changed => changed.RelativePath,
        RenameName.Numbered numbered => numbered.RelativePath,
        _ => null
    };

    private static string Describe(RenameNameError error) => error switch
    {
        RenameNameError.MissingModified => "No date modified",
        RenameNameError.MissingTaken => "No date taken",
        RenameNameError.MissingClipboard => "No text on the clipboard",
        RenameNameError.DateOutOfRange => "Not valid: the date is out of range",
        RenameNameError.SearchTimedOut => "Not valid: Search for took too long",
        RenameNameError.NumberingUnavailable => "Not valid: no numbered name is free",
        _ => "Not valid: a name can't contain : * ? \" < > | or be a Windows device name"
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
    private string? _ruleError;
    private string? _message;
    private bool _updating;

    private LastBatch? _lastBatch;
    private bool _running;
    private bool _changedWhileRunning;
    private string? _busyText;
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
        Undo = new(() => _ = Work.ObserveAsync(UndoAsync()), () => !_busy && _lastBatch is not null);
        Reset = new(ResetFields, () => !_busy && (_fields != RenameFields.Default || !_edits.IsEmpty));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised before the person's command takes rows out of the list, so the table removes them at once.</summary>
    internal event Action<IReadOnlyList<RenameItem>>? Releasing;

    public OperationCommand Rename { get; }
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

    public string Status => _busyText ?? (_updating ? "Updating names…" : _ruleError ?? _message ??
        (_items.IsEmpty || _shownVersion == 0 ? string.Empty : _plan.Summary));

    public bool IsStatusError => _busyText is null && !_updating && _ruleError is not null;

    public string EmptyTitle => _allRenamed ? "Every entry was renamed" : "Nothing to rename";

    public string EmptyDetail => _allRenamed ? string.Empty : "Select entries in a panel, then press Ctrl+M.";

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
        _sort = null;
        _opened = DateTimeOffset.Now;
        _variables = ReadVariables();
        _plan = RenamePlan.Empty;
        ListVersion++;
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
        SetAllRenamed(false);
        Raise(nameof(Rows));
        Refresh();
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
            _message = $"Couldn't save the saved renames: {error.Message}";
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
        var known = _known;
        try
        {
            var parse = await RenameRule.ParseAsync(fields.Masks, fields.Counter, fields.Transform, token);
            if (version != _version)
                return false;
            if (parse is not RenameRuleParse.Ready { Rule: var rule })
            {
                _ruleError = Describe(parse, fields);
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
            var rows = ImmutableArray.CreateRange(items, static item => item.Row);
            var names = await rule.PreviewAsync(rows, context, known, token);
            var plan = await Task.Run(() => RenamePlan.Build(items, names, edits, known, token), token);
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
            plan.Items[index].Show(view.NewName, view.State, view.StateText);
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

    private async Task RenameAsync()
    {
        if (_running || _closed)
            return;
        // Enter can arrive before the names of the last keystroke; Rename then waits for them.
        while (_shownVersion != _version)
        {
            var pending = _pending;
            if (!await pending && ReferenceEquals(pending, _pending))
                return;
            if (_running || _closed)
                return;
        }
        if (_ruleError is not null || _plan.Changed == 0)
            return;

        var plan = _plan;
        var generation = _generation;
        _ = Work.ObserveAsync(RememberAsync(_fields));
        var report = await RunAsync("Renaming…",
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
            _lastBatch = new(report, plan.Items[0].Row.Parent, UndoQuestion(plan, report, renamed));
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
                        view = view with
                        {
                            State = RenameItemState.Failed,
                            StateText = $"Couldn't rename: {OperationText.Reason(failure.Outcome)}"
                        };
                        break;
                    case RenameOutcome.NotStarted:
                        failed++;
                        view = view with { State = RenameItemState.Failed, StateText = "Not renamed: Rename stopped" };
                        break;
                    case RenameOutcome.Duplicate:
                        name = new RenameName.Unchanged();
                        view = new(item.OldName, RenameItemState.Invalid, "Listed twice");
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
            SetAllRenamed(_items.IsEmpty);
            _version++;
            Show(new RenamePlan(_items, names.ToImmutable(), views.ToImmutable()), _version);
            Raise(nameof(Rows));
        }
        else
            failed = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Failed or RenameOutcome.NotStarted);

        _message = (renamed == 1 ? "Renamed 1 entry." : $"Renamed {renamed:N0} entries.") +
            (failed == 0 ? string.Empty : failed == 1 ? " 1 couldn't be renamed." : $" {failed:N0} couldn't be renamed.");
        RaiseStatus();
        RefreshCommands();
    }

    private static string UndoQuestion(RenamePlan plan, RenameReport report, int renamed)
    {
        if (renamed != 1)
            return $"Undo the last Multi-Rename of {renamed:N0} entries?";
        for (var index = 0; ; index++)
        {
            if (report.Outcomes[index] is RenameOutcome.Renamed { RelativePath: var to })
                return $"Undo renaming \"{plan.Items[index].OldName}\" to \"{to}\"?";
        }
    }

    private async Task UndoAsync()
    {
        if (_running || _closed || _lastBatch is not { } batch)
            return;
        if (!await _confirmUndo(batch.Question) || _running || _closed || !ReferenceEquals(batch, _lastBatch))
            return;

        var report = await RunAsync("Undoing…", () => _undo(batch.Report, batch.Folder));
        if (_closed || report is null)
            return;
        // Only the last batch is kept, and an Undo is not kept itself.
        _lastBatch = null;
        var undone = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Renamed);
        var failed = report.Outcomes.Count(static outcome => outcome is RenameOutcome.Failed or RenameOutcome.NotStarted);
        _message = (undone == 1 ? "Undid the rename of 1 entry." : $"Undid the renames of {undone:N0} entries.") +
            (failed == 0 ? string.Empty : failed == 1 ? " 1 couldn't be undone." : $" {failed:N0} couldn't be undone.");
        RaiseStatus();
        RefreshCommands();
        if (_changedWhileRunning)
            Refresh();
    }

    /// <summary>Runs one batch. Changes meanwhile wait for its end, and the page dims only for a slow batch.</summary>
    private async Task<RenameReport?> RunAsync(string busyText, Func<Task<RenameReport?>> run)
    {
        _running = true;
        _changedWhileRunning = false;
        using var ended = new CancellationTokenSource();
        _ = Work.ObserveAsync(ShowBusyAsync(busyText, ended.Token));
        try
        {
            return await run();
        }
        finally
        {
            ended.Cancel();
            _running = false;
            _busyText = null;
            _busy = false;
            RaiseStatus();
            RefreshCommands();
        }
    }

    private async Task ShowBusyAsync(string text, CancellationToken ended)
    {
        try
        {
            await Task.Delay(BusyDelay, ended);
            if (ended.IsCancellationRequested)
                return;
            _busyText = text;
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

    private static string Describe(RenameRuleParse parse, RenameFields fields) => parse switch
    {
        RenameRuleParse.Invalid { Error: RenameMaskError.Unclosed } => "A [ has no ].",
        RenameRuleParse.Invalid { Error: RenameMaskError.Unknown } invalid => $"{Excerpt(invalid, fields)} isn't a placeholder.",
        RenameRuleParse.Invalid invalid => $"The {(invalid.Field == RenameField.Extension ? "extension" : "name")} mask is too long.",
        RenameRuleParse.InvalidExpression expression =>
            $"{(expression.Field == RenameField.Replacement ? "Replace with" : "Search for")} isn't valid: {expression.Reason}",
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

    private void RefreshCommands()
    {
        Rename.Refresh();
        Undo.Refresh();
        Reset.Refresh();
    }

    private void RaiseStatus()
    {
        Raise(nameof(Status));
        Raise(nameof(IsStatusError));
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new(property));

    /// <summary>The batch Undo reverses, the folder its operation names, and the question Undo asks.</summary>
    private sealed record LastBatch(RenameReport Report, string Folder, string Question);
}
