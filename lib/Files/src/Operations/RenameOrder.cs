using System.Collections.Immutable;

namespace Syno.Files;

internal readonly record struct RenameTransition(string Source, string Destination, bool IsDirectory);

internal enum RenameStepKind { Final, Temporary, NumberedTarget, DuplicateSource, InsideSource }

internal readonly record struct RenameStep(int Row, RenameStepKind Kind);

/// <summary>Orders the captured paths before the worker opens either side of a rename.</summary>
/// <remarks>
/// Every step uses the paths that existed before the batch: an entry runs before the nearest batch folder
/// that holds its source or its destination.
/// </remarks>
internal sealed class RenameOrder
{
    private readonly Node[] _nodes;
    private readonly Queue<int> _ready = new();
    private readonly Queue<int> _canStage = new();
    private readonly Queue<int> _waiting = new();
    private readonly ImmutableArray<RenameStep>.Builder _steps;
    private readonly CancellationToken _token;
    private int _pending;

    private RenameOrder(int count, CancellationToken token)
    {
        _nodes = new Node[count];
        _steps = ImmutableArray.CreateBuilder<RenameStep>(count);
        _pending = count;
        _token = token;
    }

    internal static ImmutableArray<RenameStep> Build(ImmutableArray<RenameTransition> entries, CancellationToken token = default)
    {
        var order = new RenameOrder(entries.Length, token);
        order.ReadDependencies(entries);
        return order.Build();
    }

    private void ReadDependencies(ImmutableArray<RenameTransition> entries)
    {
        var sources = new Dictionary<string, int>(entries.Length, StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < entries.Length; index++)
        {
            _token.ThrowIfCancellationRequested();
            var entry = entries[index];
            if (!sources.TryAdd(entry.Source, index))
                Reject(index, RenameStepKind.DuplicateSource);
            else if (entry.IsDirectory && Contains(entry.Source, entry.Destination))
                Reject(index, RenameStepKind.InsideSource);
        }

        var lookup = sources.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var index = 0; index < entries.Length; index++)
        {
            _token.ThrowIfCancellationRequested();
            ref var node = ref _nodes[index];
            if (node.Finished)
                continue;
            var entry = entries[index];
            if (!targets.Add(entry.Destination))
                node.NeedsNumber = true;
            else if (sources.TryGetValue(entry.Destination, out var holder) && holder != index)
            {
                if (_nodes[holder].Finished)
                    node.NeedsNumber = true;
                else
                {
                    node.Blocker = holder;
                    _nodes[holder].Waiter = index;
                }
            }

            node.SourceFolder = FindFolder(entry.Source);
            if (node.SourceFolder is { } source)
                _nodes[source].Inner++;
            var destination = FindFolder(entry.Destination);
            if (destination != node.SourceFolder && destination is { } target)
            {
                node.DestinationFolder = target;
                _nodes[target].Inner++;
            }
        }

        for (var index = 0; index < entries.Length; index++)
            Release(index);

        int? FindFolder(ReadOnlySpan<char> path)
        {
            for (var separator = path.LastIndexOf('\\'); separator > 0; separator = path.LastIndexOf('\\'))
            {
                path = path[..separator];
                if (lookup.TryGetValue(path, out var folder) &&
                    entries[folder].IsDirectory && !_nodes[folder].Finished)
                    return folder;
            }
            return null;
        }
    }

    private ImmutableArray<RenameStep> Build()
    {
        while (_pending > 0)
        {
            _token.ThrowIfCancellationRequested();
            if (_ready.TryDequeue(out var row))
            {
                if (_nodes[row].Finished)
                    continue;
                _steps.Add(new(row, _nodes[row].NeedsNumber ? RenameStepKind.NumberedTarget : RenameStepKind.Final));
                Finish(row, leavesName: true);
            }
            else if (_canStage.TryDequeue(out row))
            {
                ref var candidate = ref _nodes[row];
                if (!candidate.Finished && !candidate.IsTemporary && candidate.Inner == 0 && candidate.Waiter is not null)
                {
                    _steps.Add(new(row, RenameStepKind.Temporary));
                    candidate.IsTemporary = true;
                    ReleaseName(row, leavesName: true);
                }
            }
            else if (_waiting.TryDequeue(out row))
            {
                ref var candidate = ref _nodes[row];
                if (!candidate.Finished && candidate.Blocker is { } blocker)
                {
                    candidate.Blocker = null;
                    _nodes[blocker].Waiter = null;
                    candidate.NeedsNumber = true;
                    Release(row);
                }
            }
            else
                Reject(FindContainmentCycle(), RenameStepKind.InsideSource);
        }
        return _steps.ToImmutable();
    }

    /// <summary>Finds a folder that waits, through other folders, for an entry that moves into it.</summary>
    /// <remarks>
    /// Called only when no queue holds a row, so every unfinished row waits for an unfinished row that it holds.
    /// Following those rows must return to one of them.
    /// </remarks>
    private int FindContainmentCycle()
    {
        var inner = new int[_nodes.Length];
        var start = -1;
        for (var index = 0; index < _nodes.Length; index++)
        {
            ref var node = ref _nodes[index];
            if (node.Finished)
                continue;
            start = index;
            if (node.SourceFolder is { } source && !_nodes[source].Finished)
                inner[source] = index;
            if (node.DestinationFolder is { } destination && !_nodes[destination].Finished)
                inner[destination] = index;
        }

        var visited = new bool[_nodes.Length];
        var row = start;
        while (!visited[row])
        {
            _token.ThrowIfCancellationRequested();
            visited[row] = true;
            row = inner[row];
        }
        return row;
    }

    private void Release(int index)
    {
        ref var node = ref _nodes[index];
        if (node.Finished || node.Inner != 0)
            return;
        if (node.Blocker is null)
            _ready.Enqueue(index);
        else
        {
            _waiting.Enqueue(index);
            if (!node.IsTemporary && node.Waiter is not null)
                _canStage.Enqueue(index);
        }
    }

    private void Reject(int index, RenameStepKind kind)
    {
        _steps.Add(new(index, kind));
        Finish(index, leavesName: false);
    }

    private void Finish(int index, bool leavesName)
    {
        ref var node = ref _nodes[index];
        node.Finished = true;
        _pending--;
        if (node.Blocker is { } blocker)
            _nodes[blocker].Waiter = null;
        ReleaseName(index, leavesName);
        if (node.SourceFolder is { } source)
            InnerFinished(source);
        if (node.DestinationFolder is { } destination)
            InnerFinished(destination);
    }

    private void ReleaseName(int index, bool leavesName)
    {
        ref var node = ref _nodes[index];
        if (node.Waiter is not { } waiting)
            return;
        node.Waiter = null;
        _nodes[waiting].Blocker = null;
        _nodes[waiting].NeedsNumber |= !leavesName;
        Release(waiting);
    }

    private void InnerFinished(int index)
    {
        _nodes[index].Inner--;
        Release(index);
    }

    private static bool Contains(string folder, string path) =>
        path.Length > folder.Length && path[folder.Length] == '\\' &&
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    private struct Node
    {
        internal int? Blocker;
        internal int? Waiter;
        // The nearest batch folders that hold the row's source and its destination. Each one moves after the row.
        internal int? SourceFolder;
        internal int? DestinationFolder;
        // Unfinished rows whose source or destination this folder holds.
        internal int Inner;
        internal bool IsTemporary;
        internal bool Finished;
        internal bool NeedsNumber;
    }
}
