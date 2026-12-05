namespace Syno.Index;

public enum IndexFailureKind
{
    Unavailable,
    TimedOut,
    Untrusted,
    Incompatible,
    Refused,
    InvalidReply,
    UnknownRequest,
    SnapshotExpired
}

public sealed record IndexFailure(IndexFailureKind Kind, string Message);

public abstract record IndexOutcome<T>
{
    private IndexOutcome() { }

    public sealed record Available(T Value) : IndexOutcome<T>;
    public sealed record Failed(IndexFailure Failure) : IndexOutcome<T>;
}

internal sealed class IndexRequestException(IndexFailureKind kind, string message, Exception? inner = null)
    : IOException(message, inner)
{
    internal IndexFailureKind Kind { get; } = kind;
}
