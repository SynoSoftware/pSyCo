using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>What the line under a Not done table says about the chosen problems: for one file its own facts, for
/// several what they have in common.</summary>
/// <param name="Label">Stands before the parts, such as "Open in"; empty when the parts need none.</param>
/// <param name="Parts">What the problems divide into. A press on one of several chooses its problems alone.</param>
/// <param name="Pairs">A label and a value each.</param>
/// <param name="Total">The files' size, with how many sizes are unknown.</param>
/// <param name="Single">The one chosen problem, which Show and Compare open; null for several.</param>
internal sealed record ProblemFacts(string Label, ImmutableArray<ProblemPart> Parts, ImmutableArray<(string Label, string Text)> Pairs,
    string Total, Problem? Single)
{
    // The line has room for about this many beside the size at 600 pixels.
    private const int MostParts = 5;

    internal static ProblemFacts None { get; } = new(string.Empty, [], [], string.Empty, null);

    internal static ProblemFacts Read(IReadOnlyList<Problem> chosen)
    {
        if (chosen.Count == 0)
            return None;
        if (chosen is [var single])
            return ReadOne(single);

        var unknown = chosen.Count(static problem => problem.Size is null);
        var total = ByteSize.Total(chosen.Count, unknown, (ulong)chosen.Sum(static problem => problem.Size ?? 0)) ?? string.Empty;
        var kinds = chosen.GroupBy(static problem => problem.Reason).OrderBy(static kind => kind.Key).ToArray();
        if (kinds.Length > 1)
        {
            return None with
            {
                Total = total,
                Parts = [.. kinds.Select(static kind => new ProblemPart(Short(kind.Key, kind.Count()), [.. kind]))]
            };
        }
        return kinds[0].Key switch
        {
            ProblemReason.InUse => ReadPrograms(chosen, total),
            ProblemReason.Exists => new(Strings.Get("problems", "source_is"),
                Cut(chosen.GroupBy(static problem => problem.Age switch { > 0 => 1, < 0 => 2, 0 => 3, _ => 4 }).OrderBy(static age => age.Key)
                    .Select(static age => new ProblemPart(WordAge(age.Key, age.Count()), [.. age]))), [], total, null),
            var reason => None with
            {
                Total = total,
                Parts = [.. chosen.GroupBy(static problem => problem.HasFailedAgain).OrderBy(static again => again.Key).Select(again =>
                    new ProblemPart(again.Key ? Strings.Format("problems", "failed_again_count", again.Count()) : Short(reason, again.Count()), [.. again]))]
            }
        };
    }

    private static ProblemFacts ReadOne(Problem problem)
    {
        var size = problem.Size is { } known ? ByteSize.Format(known) : Strings.Get("problems", "unknown");
        if (problem.Existing is { } found)
        {
            return None with
            {
                Single = problem,
                Pairs =
                [
                    (Strings.Get("problems", "source"), Describe(found.Source)),
                    (Strings.Get("problems", "existing"), found.Existing is { } existing ? Describe(existing) : problem.Cause)
                ]
            };
        }
        var cause = problem.Reason == ProblemReason.InUse
            ? (Strings.Get("problems", "open_in"), problem.Programs is { Count: > 0 } programs ? string.Join(", ", programs) : Strings.Get("problems", "unknown_program"))
            : (Strings.Get("operations", "reason"), problem.Cause);
        return None with { Single = problem, Pairs = [cause, (Strings.Get("search", "size"), size)] };
    }

    private static string Describe(FileVersion version) => (version.Size, version.Modified) switch
    {
        ({ } size, { } modified) => OperationText.Join(ByteSize.Format(size), ListFormats.Date(modified)),
        ({ } size, null) => ByteSize.Format(size),
        (null, { } modified) => ListFormats.Date(modified),
        _ => Strings.Get("problems", "unknown")
    };

    private static ProblemFacts ReadPrograms(IReadOnlyList<Problem> chosen, string total)
    {
        // A file that several programs use counts for the first of them, so the counts add up to the files.
        var programs = chosen.Where(static problem => problem.Programs is { Count: > 0 }).GroupBy(static problem => problem.Programs![0])
            .OrderByDescending(static program => program.Count())
            .Select(static program => new ProblemPart(Strings.Format("problems", "program_files", program.Key, program.Count()), [.. program]))
            .ToList();
        if (programs.Count == 0)
            return None with { Total = total, Parts = [new(Short(ProblemReason.InUse, chosen.Count), [.. chosen])] };
        ImmutableArray<Problem> unknown = [.. chosen.Where(static problem => problem.Programs is not { Count: > 0 })];
        if (!unknown.IsEmpty)
            programs.Add(new(Strings.Format("problems", "unknown_programs", unknown.Length), unknown));
        return new(Strings.Get("problems", "open_in"), Cut(programs), [], total, null);
    }

    /// <summary>Joins the smallest parts into one when the line has no room for all.</summary>
    private static ImmutableArray<ProblemPart> Cut(IEnumerable<ProblemPart> parts)
    {
        ImmutableArray<ProblemPart> all = [.. parts];
        if (all.Length <= MostParts)
            return all;
        ImmutableArray<Problem> rest = [.. all[(MostParts - 1)..].SelectMany(static part => part.Problems)];
        return [.. all[..(MostParts - 1)], new(Strings.Format("problems", "others", rest.Length), rest)];
    }

    private static string WordAge(int age, int count) => age switch
    {
        1 => Strings.Format("problems", "newer_count", count),
        2 => Strings.Format("problems", "older_count", count),
        3 => Strings.Format("problems", "same_date_count", count),
        _ => Strings.Format("problems", "others", count)
    };

    /// <summary>A count with the reason in one word, such as "204 denied".</summary>
    internal static string Short(ProblemReason reason, int count) => reason switch
    {
        ProblemReason.InUse => Strings.Format("problems", "in_use_count", count),
        ProblemReason.AccessDenied => Strings.Format("problems", "denied_count", count),
        ProblemReason.Exists => Strings.Format("problems", "exist_count", count),
        ProblemReason.KeptNewer => Strings.Format("problems", "kept_newer_count", count),
        ProblemReason.KeptSameDate => Strings.Format("problems", "kept_same_date_count", count),
        ProblemReason.Unreadable => Strings.Format("problems", "unreadable_count", count),
        ProblemReason.TooLarge => Strings.Format("problems", "too_large_count", count),
        ProblemReason.NotFound => Strings.Format("problems", "not_found_count", count),
        ProblemReason.Damaged => Strings.Format("problems", "damaged_count", count),
        _ => Strings.Format("problems", "others", count)
    };
}

/// <summary>Some of the chosen problems under one word, such as "Outlook 10" or "78 newer".</summary>
internal sealed record ProblemPart(string Text, ImmutableArray<Problem> Problems);
