using System.Collections.Immutable;

namespace Syno.Files;

public sealed partial record TextComparison
{
    private const int UndoSteps = 128;
    private const int UndoCharacters = 16 * 1024 * 1024;

    private ImmutableList<UndoStep> History { get; init; } = [];

    public bool CanUndo => !History.IsEmpty;

    /// <summary>Undoes the latest retained edit or merge on either side.</summary>
    public Task<TextComparison> UndoAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Undo(cancellationToken), cancellationToken);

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

        var history = History.Add(new(side, prefix, editedEnd - prefix, old[prefix..end]));
        var characters = history.Sum(step => step.Removed.Length);
        while (history.Count > UndoSteps || characters > UndoCharacters)
        {
            characters -= history[0].Removed.Length;
            history = history.RemoveAt(0);
        }
        return WithEdit(side, edited, token) with { History = history };
    }

    private TextComparison Undo(CancellationToken token)
    {
        if (History.IsEmpty)
            return this;
        var step = History[^1];
        var edited = Document(step.Side);
        var text = edited.Text.AsSpan();
        var restored = string.Concat(text[..step.Offset], step.Removed, text[(step.Offset + step.Inserted)..]);
        return WithEdit(step.Side, edited.Edit(restored, token), token) with { History = History.RemoveAt(History.Count - 1) };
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
