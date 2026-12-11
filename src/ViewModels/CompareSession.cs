using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

internal abstract record CompareOpening
{
    private CompareOpening() { }

    internal sealed record ChooseFiles(CompareTargets Targets) : CompareOpening;
    internal sealed record BuiltIn(CompareSession Session) : CompareOpening;
    internal sealed record External : CompareOpening;
    internal sealed record Failed(CompareTargets.Pair Targets, Exception Error) : CompareOpening;
}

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

    private CompareSession(ContentComparison result, ViewerFile[] files)
    {
        Result = result;
        _files = files;
    }

    internal ContentComparison Result { get; private set; }
    internal bool HasChanges => Result is ContentComparison.Text text &&
        (text.Result.Left.IsModified || text.Result.Right.IsModified);
    internal bool IsSaving => _save is not null;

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
            return new(result, keepFiles ? files : []);
        }
        finally
        {
            if (!keepFiles)
                await Task.WhenAll(CloseFileAsync(left), CloseFileAsync(right)).ConfigureAwait(false);
        }
    }

    internal Task EditAsync(CompareSide side, string text) => ChangeAsync((revision, token) => revision.EditAsync(side, text, token));

    internal Task<bool> MergeAsync(TextComparison displayed, CompareSide side, TextRowRange rows) =>
        ChangeAsync((revision, token) => revision.MergeAsync(side, rows, token), displayed);

    internal Task<bool> ResyncAsync(TextComparison displayed, TextLinePair pair) =>
        ChangeAsync((revision, token) => revision.ResyncAsync(pair, token), displayed);

    internal Task UndoAsync() => ChangeAsync((revision, token) => revision.UndoAsync(token));

    internal async Task<ComparisonTextMatch?> FindAsync(TextComparison displayed, TextFindQuery query,
        ComparisonCaret caret, ViewerFindDirection direction)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (!ReferenceEquals(displayed, Text()))
            throw new OperationCanceledException();

        await using var request = new ReadCancellation();
        CancelFind();
        _find = request;
        try
        {
            var match = await displayed.FindAsync(query, caret, direction, request.Token);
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
        var captured = InOrder(() => Task.FromResult(Text()));
        _ = Work.ObserveAsync(CompleteSaveAsync(captured, left, right, delivery));
        return delivery.Task;
    }

    /// <summary>Checks for unsaved text after accepting earlier changes and the outcome of any pending save.</summary>
    internal async Task<bool> CheckUnsavedChangesAsync()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_save is { } saving)
            await saving.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        return await InOrder(() => Task.FromResult(HasChanges));
    }

    public ValueTask DisposeAsync() => new(_close ??= CloseAsync());

    private Task<bool> ChangeAsync(Func<TextComparison, CancellationToken, Task<TextComparison>> change, TextComparison? expected = null)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        return InOrder(async () =>
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            var revision = Text();
            if (expected is not null && !ReferenceEquals(revision, expected))
                return false;
            var revised = await change(revision, _lifetime.Token);
            Publish(revised);
            return true;
        });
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
            await InOrder(() =>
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

    private Task<T> InOrder<T>(Func<Task<T>> action)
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
