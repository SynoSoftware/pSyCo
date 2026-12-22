using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Syno.SyCo.Services.Storage;

/// <summary>
/// Writes the warnings and errors that pSyCo gives to <see cref="Trace"/> to errors.log in the data folder, so a failure
/// that showed no message can be explained later. The entries can hold the paths of the person's files; they stay on this
/// computer.
/// </summary>
internal sealed class ErrorLog(string directory) : TraceListener
{
    /// <summary>A log of this size becomes errors.previous.log, which replaces the one before it.</summary>
    internal const int MaxBytes = 1024 * 1024;
    private static readonly TimeSpan FlushLimit = TimeSpan.FromSeconds(2);
    private readonly string _path = Path.Combine(directory, "errors.log");
    private readonly string _previousPath = Path.Combine(directory, "errors.previous.log");
    // Trace calls a listener that is not thread-safe under its lock, so entries queue here in their order.
    private Task _writing = Task.CompletedTask;

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        // A more severe type has a lower number.
        if (eventType > TraceEventType.Warning)
            return;
        var time = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        var entry = $"{time} {eventType}: {message}{Environment.NewLine}";
        // Errors arrive on the UI thread too, which must not wait for a disk.
        _writing = _writing.ContinueWith(_ => Append(entry), TaskScheduler.Default);
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format,
        params object?[]? args) =>
        TraceEvent(eventCache, source, eventType, id,
            args is null || format is null ? format : string.Format(CultureInfo.InvariantCulture, format, args));

    /// <summary>Waits a short time until the entries are in the file, for a process that is about to end.</summary>
    // TraceListener's signature allows no await. The writes run on the thread pool and need no thread that waits here.
#pragma warning disable VSTHRD002
    public override void Flush() => _writing.Wait(FlushLimit);
#pragma warning restore VSTHRD002

    // Text without a severity is no warning or error.
    public override void Write(string? message)
    {
    }

    public override void WriteLine(string? message)
    {
    }

    private void Append(string entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var file = new FileInfo(_path);
            if (file.Exists && file.Length >= MaxBytes)
                File.Move(_path, _previousPath, overwrite: true);
            // A Compare window started with --compare is a process of its own and writes to the same log.
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(Encoding.UTF8.GetBytes(entry));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A log that cannot be written has nowhere to report it, and must not stop pSyCo.
        }
    }
}
