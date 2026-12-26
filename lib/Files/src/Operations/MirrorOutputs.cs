namespace Syno.Files;

/// <summary>Retains the source entries whose outputs a Mirror must verify after Sync.</summary>
internal sealed class MirrorOutputs : IDisposable
{
    private MirrorEntries? _entries;
    private long _recorded;
    private long _unchanged;

    internal TransferRoot Source { get; private set; }
    internal TransferRoot Destination { get; private set; }
    internal bool Complete { get; private set; }
    internal EntryEditOutcome? Failure { get; private set; }

    /// <summary>Sync ignored dates, so a destination file it kept can have another date than its source.</summary>
    internal bool IgnoresDate { get; private set; }

    internal void Bind(TransferRoot source, TransferRoot destination, bool ignoresDate)
    {
        Source = source;
        Destination = destination;
        IgnoresDate = ignoresDate;
    }

    internal void Record(string path, EntryIdentity identity, EntryTag tag, long? size, DateTimeOffset? modified)
    {
        if (Failure is not null)
            return;
        if (!tag.IsNameSurrogate && (tag.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (!tag.IsDirectory && (size is null || modified is null)))
        {
            Refuse(new EntryEditOutcome.UnsupportedEntry(path));
            return;
        }

        var offset = Path.EndsInDirectorySeparator(Source.Path) ? Source.Path.Length : Source.Path.Length + 1;
        try
        {
            var relative = path[offset..];
            (_entries ??= MirrorEntries.Create()).Append(new(relative, identity, tag, size, modified));
            _recorded++;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Refuse(new EntryEditOutcome.UnresolvedPath(path));
        }
    }

    /// <summary>Counts a file that the listings of both folders show as current, so nothing is left to verify.</summary>
    internal void NoteUnchanged() => _unchanged++;

    internal void Refuse(EntryEditOutcome failure) => Failure ??= failure;

    internal void Finish(TransferReport report)
    {
        if (!report.CompletedAll || Failure is not null)
            return;
        if (_recorded + _unchanged != report.Counts.Completed + report.Counts.AlreadyCurrent)
        {
            Refuse(new EntryEditOutcome.UnresolvedPath(Destination.Path));
            return;
        }
        try
        {
            _entries?.Complete();
            Complete = true;
        }
        catch (IOException)
        {
            Refuse(new EntryEditOutcome.UnresolvedPath(Destination.Path));
        }
    }

    internal IEnumerable<MirrorEntry> Read() => Complete ? _entries?.Read() ?? [] :
        throw new InvalidOperationException("Mirror output was not recorded for the completed transfer.");

    public void Dispose()
    {
        try
        {
            _entries?.Dispose();
        }
        catch (IOException) when (!Complete)
        {
            // Closing can retry a buffered write from an incomplete record.
        }
    }
}
