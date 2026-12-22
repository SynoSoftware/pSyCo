namespace Syno.SyCo.Models;

/// <summary>A limit that warns while it is on. It keeps its number while it is off.</summary>
public readonly record struct WarningLimit(bool IsOn, int Value);

/// <summary>
/// When pSyCo warns about writing. The defaults that are on catch faults, such as a log that is saved without end;
/// the others also catch normal work, such as a big download.
/// </summary>
public sealed record WarningLimits
{
    // The most that the index service accepts.
    internal const int MostWeeks = 1_000;
    internal const int MostWrites = 1_000_000;
    internal const int MostGibibytes = 100_000;

    /// <summary>What a drive writes in a week, as this many normal weeks.</summary>
    public WarningLimit DriveWeeks { get; init; } = new(true, 10);

    /// <summary>Writes to one file in an hour.</summary>
    public WarningLimit FileWrites { get; init; } = new(true, 3_600);

    public bool CopiedIntoItself { get; init; } = true;

    /// <summary>GiB that one program writes in an hour.</summary>
    public WarningLimit ProgramGibibytes { get; init; } = new(false, 8);

    /// <summary>GiB written to the files directly in one folder in an hour.</summary>
    public WarningLimit FolderGibibytes { get; init; } = new(false, 10);

    /// <summary>GiB written to one file in an hour.</summary>
    public WarningLimit FileGibibytes { get; init; } = new(false, 2);
}
