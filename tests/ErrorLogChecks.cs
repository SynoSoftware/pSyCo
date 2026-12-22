using System.Diagnostics;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;

/// <summary>A background failure that shows no message is found in the log, and the log does not grow without a limit.</summary>
static class ErrorLogChecks
{
    internal static async Task CheckAsync()
    {
        var folder = Directory.CreateTempSubdirectory("pSyCo-ErrorLog-");
        var path = Path.Join(folder.FullName, "errors.log");
        using var log = new ErrorLog(folder.FullName);
        Trace.Listeners.Add(log);
        try
        {
            await Work.ObserveAsync(Task.FromException(new InvalidOperationException("The command was lost.")));
            Trace.TraceInformation("A routine step.");
            Trace.Flush();
            var text = await File.ReadAllTextAsync(path);
            Check(text.Contains("InvalidOperationException: The command was lost.") && !text.Contains("A routine step."),
                "A failed background task left no entry, or a routine message did.");

            await File.WriteAllBytesAsync(path, new byte[ErrorLog.MaxBytes]);
            Trace.TraceWarning("After {0}.", "the limit");
            Trace.Flush();
            Check(new FileInfo(Path.Join(folder.FullName, "errors.previous.log")).Length == ErrorLog.MaxBytes &&
                (await File.ReadAllTextAsync(path)).EndsWith("Warning: After the limit." + Environment.NewLine) &&
                new FileInfo(path).Length < ErrorLog.MaxBytes,
                "A full log was not kept as the previous one, or the new entry was lost.");
        }
        finally
        {
            Trace.Listeners.Remove(log);
            folder.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
