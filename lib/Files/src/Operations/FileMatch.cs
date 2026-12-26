namespace Syno.Files;

/// <summary>The rule that calls a source file and a destination file the same, for the tree comparison and for Sync.
/// The default compares the size and the last write time exactly.</summary>
/// <param name="ByContent">Files that the size and date rule calls the same are the same only when their bytes match.</param>
/// <param name="IgnoreDate">The last write time does not count, so files with the same size are the same.</param>
public readonly record struct FileMatch(bool ByContent = false, bool IgnoreDate = false)
{
    /// <summary>Whether two files are the same by size and date. With <see cref="ByContent"/>, their bytes decide after that.
    /// Two links of one kind are the same when they lead to the same place, whatever their dates are.</summary>
    internal bool MetadataMatches(TransferEntry source, TransferEntry existing) => source.Link is { } link
        ? source.Kind == existing.Kind && link == existing.Link
        : source.Kind == TransferKind.File && existing.Kind == TransferKind.File && source.Size is not null &&
          source.Size == existing.Size && !UnfinishedFile.IsUnfinished(source, existing) &&
          (IgnoreDate || source.Modified is not null && source.Modified == existing.Modified);
}
