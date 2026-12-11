namespace Syno.Files;

/// <summary>Outcomes for the requested sides of a save, tied to the revision it wrote.</summary>
public sealed class ComparisonSaveReport
{
    internal ComparisonSaveReport(TextComparison revision, ComparisonSave? left, ComparisonSave? right)
    {
        Revision = revision;
        Left = left;
        Right = right;
    }

    internal TextComparison Revision { get; }
    public ComparisonSave? Left { get; }
    public ComparisonSave? Right { get; }
}

public sealed partial record TextComparison
{
    /// <summary>Prepares all requested sides before publishing them, then reports disk outcomes separately.</summary>
    /// <remarks>A caller keeps one save pending through <see cref="ApplySave"/> while edits may create newer revisions.</remarks>
    public Task<ComparisonSaveReport> SaveAsync(ComparisonSaveTarget? left, ComparisonSaveTarget? right,
        CancellationToken cancellationToken = default)
    {
        if (left is null && right is null)
            throw new ArgumentException("A comparison save requires at least one side.");
        return Task.Run(() => Save(left, right, cancellationToken));
    }

    /// <summary>Accepts successful saves while keeping changes made after the captured revision.</summary>
    /// <remarks>Apply the report to any pending edit of that revision before publishing the edit.</remarks>
    public TextComparison ApplySave(ComparisonSaveReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var left = Left.ApplySave(report.Revision.Left, report.Left);
        var right = Right.ApplySave(report.Revision.Right, report.Right);
        var leftSaved = !ReferenceEquals(left, Left);
        var rightSaved = !ReferenceEquals(right, Right);
        if (!leftSaved && !rightSaved)
            return this;

        var history = History.RemoveAll(step => (step.Side == CompareSide.Left ? leftSaved : rightSaved) &&
            report.Revision.History.Contains(step));
        var redone = Redone.RemoveAll(step => (step.Side == CompareSide.Left ? leftSaved : rightSaved) &&
            report.Revision.Redone.Contains(step));
        return this with { Left = left, Right = right, History = history, Redone = redone };
    }

    private ComparisonSaveReport Save(ComparisonSaveTarget? left, ComparisonSaveTarget? right, CancellationToken token)
    {
        ComparisonEncoding? a;
        ComparisonEncoding? b;
        try
        {
            token.ThrowIfCancellationRequested();
            a = left is not null ? Left.Encode(token) : null;
            b = right is not null ? Right.Encode(token) : null;
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(this, left is null ? null : new ComparisonSave.Cancelled(), right is null ? null : new ComparisonSave.Cancelled());
        }

        if (a is ComparisonEncoding.Failed || b is ComparisonEncoding.Failed)
            return new(this, Withhold(a), Withhold(b));

        return new(this,
            left is not null && a is ComparisonEncoding.Encoded first ? Left.SaveEncoded(left, first, token) : null,
            right is not null && b is ComparisonEncoding.Encoded second ? Right.SaveEncoded(right, second, token) : null);
    }

    private static ComparisonSave? Withhold(ComparisonEncoding? encoding) => encoding switch
    {
        ComparisonEncoding.Failed failure => new ComparisonSave.InvalidText(failure),
        ComparisonEncoding.Encoded => new ComparisonSave.Withheld(),
        _ => null,
    };
}
