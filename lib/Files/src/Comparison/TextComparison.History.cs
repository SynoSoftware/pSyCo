using System.Collections.Immutable;

namespace Syno.Files;

public sealed partial record TextComparison
{
    private const int UndoSteps = 128;
    private const int UndoCharacters = 16 * 1024 * 1024;

    private ImmutableList<UndoStep> History { get; init; } = [];

    /// <summary>The changes that Undo reversed, the next one to redo last. A new edit or merge clears them.</summary>
    private ImmutableList<UndoStep> Redone { get; init; } = [];

    public bool CanUndo => !History.IsEmpty;

    public bool CanRedo => !Redone.IsEmpty;

    /// <summary>Undoes the latest retained edit or merge on either side.</summary>
    public Task<TextComparison> UndoAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Undo(cancellationToken), cancellationToken);

    /// <summary>Makes again the latest change that Undo reversed.</summary>
    public Task<TextComparison> RedoAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Redo(cancellationToken), cancellationToken);

    private TextComparison ApplyEdit(CompareSide side, ComparisonText edited, CancellationToken token)
    {
        var before = Document(side);
        if (ReferenceEquals(before, edited))
            return this;

        var old = before.Text;
        var prefix = old.AsSpan().CommonPrefixLength(edited.Text.AsSpan());
        var end = old.Length;
        var editedEnd = edited.Text.Length;
        while (end > prefix && editedEnd > prefix && old[end - 1] == edited.Text[editedEnd - 1])
        {
            if (end % 4096 == 0)
                token.ThrowIfCancellationRequested();
            end--;
            editedEnd--;
        }

        var history = Bounded(History.Add(new(side, prefix, editedEnd - prefix, old[prefix..end])));
        return WithEdit(side, edited, token) with { History = history, Redone = [] };
    }

    private TextComparison Undo(CancellationToken token)
    {
        if (History.IsEmpty)
            return this;
        var (undone, reverse) = Reverse(History[^1], token);
        return undone with { History = History.RemoveAt(History.Count - 1), Redone = Bounded(Redone.Add(reverse)) };
    }

    private TextComparison Redo(CancellationToken token)
    {
        if (Redone.IsEmpty)
            return this;
        var (redone, reverse) = Reverse(Redone[^1], token);
        return redone with { History = Bounded(History.Add(reverse)), Redone = Redone.RemoveAt(Redone.Count - 1) };
    }

    /// <summary>Puts a step's removed text back in place of its inserted text.</summary>
    /// <returns>The comparison after the step, and the step that reverses it.</returns>
    private (TextComparison Comparison, UndoStep Reverse) Reverse(UndoStep step, CancellationToken token)
    {
        var edited = Document(step.Side);
        var text = edited.Text.AsSpan();
        var inserted = text.Slice(step.Offset, step.Inserted).ToString();
        var restored = string.Concat(text[..step.Offset], step.Removed, text[(step.Offset + step.Inserted)..]);
        return (WithEdit(step.Side, edited.Edit(restored, token), token),
            new(step.Side, step.Offset, step.Removed.Length, inserted));
    }

    /// <summary>Drops the oldest steps beyond the step and character limits; the newest step is at the end.</summary>
    private static ImmutableList<UndoStep> Bounded(ImmutableList<UndoStep> steps)
    {
        var characters = steps.Sum(step => step.Removed.Length);
        while (steps.Count > UndoSteps || characters > UndoCharacters)
        {
            characters -= steps[0].Removed.Length;
            steps = steps.RemoveAt(0);
        }
        return steps;
    }

    private ComparisonText Document(CompareSide side) => side == CompareSide.Left ? Left : Right;

    private TextComparison WithEdit(CompareSide side, ComparisonText document, CancellationToken token)
    {
        var draft = side == CompareSide.Left ? this with { Left = document } : this with { Right = document };
        return (draft with { Anchors = [] }).Align(token);
    }

    private sealed class UndoStep(CompareSide side, int offset, int inserted, string removed)
    {
        public CompareSide Side { get; } = side;
        public int Offset { get; } = offset;
        public int Inserted { get; } = inserted;
        public string Removed { get; } = removed;
    }
}
