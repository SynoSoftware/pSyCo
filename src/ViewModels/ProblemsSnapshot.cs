using System.Collections.Immutable;

namespace Syno.SyCo.ViewModels;

/// <summary>The problems as the page shows them at one moment, by reason and after Find. It is built from collections that
/// nothing changes meanwhile, so a worker builds it.</summary>
/// <param name="Groups">One group for each <see cref="ProblemReason"/>, in its order.</param>
/// <param name="Found">The problems that Find leaves, in the order they came.</param>
/// <param name="Left">How many problems there are, with those that Find leaves out.</param>
internal sealed record ProblemsSnapshot(ImmutableArray<ReasonGroup> Groups, ImmutableArray<Problem> Found, int Left)
{
    internal static readonly int ReasonCount = Enum.GetValues<ProblemReason>().Length;

    internal static ProblemsSnapshot Empty { get; } = Build([], string.Empty);

    internal static ProblemsSnapshot Build(IReadOnlyCollection<Problem> left, string find)
    {
        ImmutableArray<Problem> found =
            [.. left.Where(problem => find.Length == 0 || problem.Contains(find)).OrderBy(static problem => problem.Order)];
        var files = found.ToLookup(static problem => problem.Reason);
        return new([.. Enum.GetValues<ProblemReason>().Select(reason => new ReasonGroup(reason, [.. files[reason]]))], found, left.Count);
    }
}

internal sealed record ReasonGroup(ProblemReason Reason, ImmutableArray<Problem> Files);
