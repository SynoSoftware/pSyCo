using System.Runtime.InteropServices;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>Owns one Compare window's revision, pending save, and open Hex files on the window thread.</summary>
internal sealed class CompareSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ViewerFile[] _files;
    private Task _changes = Task.CompletedTask;
    private ReadCancellation? _find;
    private Task? _save;
    private Task? _close;
    private bool _closed;

    private CompareSession(ContentComparison result, ViewerFile[] files, ViewerEncoding leftEncoding, ViewerEncoding rightEncoding)
    {
        Result = result;
        _files = files;
        LeftEncoding = leftEncoding;
        RightEncoding = rightEncoding;
    }

    internal ContentComparison Result { get; private set; }
    internal bool HasChanges => Result is ContentComparison.Text text &&
        (text.Result.Left.IsModified || text.Result.Right.IsModified);
    internal bool IsSaving => _save is not null;

    /// <summary>The encoding each side was read in: the one chosen for it, or the one the Viewer detects.</summary>
    internal ViewerEncoding LeftEncoding { get; }

    /// <inheritdoc cref="LeftEncoding"/>
    internal ViewerEncoding RightEncoding { get; }

    internal event EventHandler? Changed;

    internal static async Task<CompareSession> OpenAsync(CompareTargets.Pair pair, TextComparisonOptions? options = null,
        bool binary = false, CancellationToken cancellationToken = default)
    {
        var left = OpenFileAsync(pair.Left, cancellationToken);
        var right = OpenFileAsync(pair.Right, cancellationToken);
        var keepFiles = false;
        try
        {
            var files = await Task.WhenAll(left, right).ConfigureAwait(false);
            var result = await ContentComparison.ScanAsync(files[0], files[1], options, binary, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            keepFiles = result is ContentComparison.Binary;
            return new(result, keepFiles ? files : [],
                options?.LeftEncoding ?? files[0].Format.Encoding, options?.RightEncoding ?? files[1].Format.Encoding);
        }
        finally
        {
            if (!keepFiles)
                await Task.WhenAll(CloseFileAsync(left), CloseFileAsync(right)).ConfigureAwait(false);
        }
    }

    internal Task EditAsync(CompareSide side, string text) => ChangeAsync((revision, token) => revision.EditAsync(side, text, token));

    /// <summary>
    /// Puts <paramref name="text"/> in place of the line that a row shows on <paramref name="side"/>, or, where that
    /// side has no line in the row, before its next line. Refused when the rows changed since they were displayed.
    /// </summary>
    internal Task<bool> EditRowAsync(TextComparison displayed, CompareSide side, int row, string text) =>
        ChangeAsync((revision, token) => Task.Run(() =>
        {
            var line = revision.LineAt(side, row);
            var hasLine = row < revision.RowCount && revision.LineAt(side, row + 1) > line;
            var document = side == CompareSide.Left ? revision.Left : revision.Right;
            return revision.EditAsync(side, Replace(document, line, hasLine, text), token);
        }, token), displayed);

    internal Task<bool> MergeAsync(TextComparison displayed, CompareSide side, TextRowRange rows) =>
        ChangeAsync((revision, token) => revision.MergeAsync(side, rows, token), displayed);

    internal Task<bool> ResyncAsync(TextComparison displayed, TextLinePair pair) =>
        ChangeAsync((revision, token) => revision.ResyncAsync(pair, token), displayed);

    internal Task<bool> ClearPairsAsync(TextComparison displayed) =>
        ChangeAsync((revision, token) => revision.ClearPairsAsync(token), displayed);

    internal Task UndoAsync() => ChangeAsync((revision, token) => revision.UndoAsync(token));

    internal Task RedoAsync() => ChangeAsync((revision, token) => revision.RedoAsync(token));

    internal Task<ComparisonTextMatch?> FindAsync(TextComparison displayed, TextFindQuery query,
        ComparisonCaret caret, ViewerFindDirection direction) =>
        FindAsync(displayed, token => displayed.FindAsync(query, caret, direction, token));

    /// <summary>Finds in a Hex comparison; <paramref name="find"/> runs one of its Find overloads.</summary>
    internal Task<BinaryComparisonMatch?> FindAsync(BinaryComparison displayed,
        Func<BinaryComparison, CancellationToken, Task<BinaryComparisonMatch?>> find) =>
        FindAsync(displayed, token => find(displayed, token));

    private async Task<T> FindAsync<T>(object displayed, Func<CancellationToken, Task<T>> find)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var shown = Result switch
        {
            ContentComparison.Text text => (object)text.Result,
            ContentComparison.Binary binary => binary.Result,
            _ => null
        };
        if (!ReferenceEquals(displayed, shown))
            throw new OperationCanceledException();

        await using var request = new ReadCancellation();
        CancelFind();
        _find = request;
        try
        {
            var match = await find(request.Token);
            request.Token.ThrowIfCancellationRequested();
            return match;
        }
        finally
        {
            if (_find == request)
                _find = null;
        }
    }

    internal void CancelFind()
    {
        var previous = _find;
        _find = null;
        previous?.Cancel();
    }

    internal Task<ComparisonSaveReport> SaveAsync(ComparisonSaveTarget? left, ComparisonSaveTarget? right)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_save is not null)
            throw new InvalidOperationException("A comparison save is already pending.");
        var delivery = new TaskCompletionSource<ComparisonSaveReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        _save = delivery.Task;
        var captured = InOrderAsync(() => Task.FromResult(Text()));
        _ = Work.ObserveAsync(CompleteSaveAsync(captured, left, right, delivery));
        return delivery.Task;
    }

    /// <summary>Checks for unsaved text after accepting earlier changes and the outcome of any pending save.</summary>
    internal async Task<bool> CheckUnsavedChangesAsync()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_save is { } saving)
            await saving.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        return await InOrderAsync(() => Task.FromResult(HasChanges));
    }

    public ValueTask DisposeAsync() => new(_close ??= CloseAsync());

    private Task<bool> ChangeAsync(Func<TextComparison, CancellationToken, Task<TextComparison>> change, TextComparison? expected = null)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        return InOrderAsync(async () =>
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            var revision = Text();
            if (expected is not null && !ShowsSameRows(revision, expected))
                return false;
            var revised = await change(revision, _lifetime.Token);
            Publish(revised);
            return true;
        });
    }

    // A finished save gives a new revision with the same text and rows, so a change that the person aimed at the
    // rows before it still lands where they aimed it.
    private static bool ShowsSameRows(TextComparison revision, TextComparison displayed) =>
        ReferenceEquals(revision, displayed) || (revision.Changes == displayed.Changes &&
            ReferenceEquals(revision.Left.Text, displayed.Left.Text) && ReferenceEquals(revision.Right.Text, displayed.Right.Text));

    private static string Replace(ComparisonText document, int line, bool hasLine, string text)
    {
        var whole = document.Text;
        if (line < document.Lines.Length)
        {
            // Each line is a slice of the side's text, so its place in that text is the slice's start.
            if (!MemoryMarshal.TryGetString(document.Lines[line], out _, out var start, out var length))
                throw new InvalidOperationException("A comparison line is not part of its text.");
            return hasLine
                ? string.Concat(whole.AsSpan(0, start), text, whole.AsSpan(start + length))
                : string.Concat(whole.AsSpan(0, start), text + "\n", whole.AsSpan(start));
        }
        var separator = whole.Length == 0 || whole[^1] is '\n' or '\r' ? string.Empty : "\n";
        return string.Concat(whole, separator, text);
    }

    private async Task CompleteSaveAsync(Task<TextComparison> captured, ComparisonSaveTarget? left, ComparisonSaveTarget? right,
        TaskCompletionSource<ComparisonSaveReport> delivery)
    {
        try
        {
            if (!_closed)
                Changed?.Invoke(this, EventArgs.Empty);
            var revision = await captured;
            var report = await revision.SaveAsync(left, right, _lifetime.Token);
            await InOrderAsync(() =>
            {
                if (!_closed)
                    Publish(Text().ApplySave(report));
                return Task.FromResult(report);
            });
            delivery.SetResult(report);
        }
        catch (Exception error)
        {
            delivery.SetException(error);
        }
        finally
        {
            _save = null;
            if (!_closed)
                Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private TextComparison Text() => Result is ContentComparison.Text text ? text.Result
        : throw new InvalidOperationException("Only text comparisons can be changed or saved.");

    private void Publish(TextComparison revision)
    {
        if (_closed || ReferenceEquals(revision, Text()))
            return;
        CancelFind();
        Result = new ContentComparison.Text(revision);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private Task<T> InOrderAsync<T>(Func<Task<T>> action)
    {
        var previous = _changes;
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _changes = turn.Task;
        return RunAfterAsync(previous, action, turn);
    }

    private static async Task<T> RunAfterAsync<T>(Task previous, Func<Task<T>> action, TaskCompletionSource turn)
    {
        try
        {
            await previous;
            return await action();
        }
        finally
        {
            turn.SetResult();
        }
    }

    private async Task CloseAsync()
    {
        _closed = true;
        Changed = null;
        CancelFind();
        var pending = Task.WhenAll(_changes, _save ?? Task.CompletedTask);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _lifetime.Dispose();
        await Task.WhenAll(_files.Select(file => file.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    private static async Task<ViewerFile> OpenFileAsync(string path, CancellationToken token)
    {
        try
        {
            return await ViewerFile.OpenAsync(path, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ComparisonReadException(path, error);
        }
    }

    private static async Task CloseFileAsync(Task<ViewerFile> opened)
    {
        if (opened.IsCompletedSuccessfully)
        {
            var file = await opened.ConfigureAwait(false);
            await file.DisposeAsync().ConfigureAwait(false);
        }
    }
}
