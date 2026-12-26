using System.Globalization;
using System.Text.Json;

namespace Syno.SyCo.Services.Storage;

/// <summary>
/// A file in the data folder that pSyCo reads whole and replaces whole. A save writes a temporary file that then
/// replaces it. After a failed read the owner holds defaults, so the next save first moves the unread file aside
/// under a dated name; what the person saved in it is never overwritten.
/// </summary>
/// <remarks>Its owner runs one read or save at a time, off the UI thread.</remarks>
internal sealed class SavedFile(string path, int maxBytes)
{
    private bool _isUnread;

    /// <returns>What <paramref name="parse"/> makes of the file's text. Null without an error when there is no file, and null
    /// with the error when the file could not be read.</returns>
    internal (T? Content, Exception? Error) Read<T>(Func<string, T> parse) where T : class
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > maxBytes)
                throw new InvalidDataException($"{Path.GetFileName(path)} is too large.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            // A person may edit the file in a program that saves it as ANSI or with a byte-order mark.
            var content = parse(FileText.Decode(bytes));
            _isUnread = false;
            return (content, null);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            _isUnread = false;
            return (null, null);
        }
        // JsonObject throws ArgumentException for a name that a file repeats, and reading a text throws
        // InvalidOperationException for an escape such as \ud800 that is half a character.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or InvalidOperationException)
        {
            _isUnread = true;
            return (null, error);
        }
    }

    internal void Write(Action<Stream> write) => Replace(path, write, _isUnread ? MoveAside : null);

    /// <summary>Writes a file whole: until <paramref name="write"/> has succeeded, a file that has the name stays as it is.</summary>
    /// <param name="write">Leaves the stream open.</param>
    /// <param name="beforeReplace">Runs when the new content is on the disk and does not have its name yet.</param>
    internal static void Replace(string path, Action<Stream> write, Action? beforeReplace = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            beforeReplace?.Invoke();
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Report the save failure even if its temporary file cannot be removed.
            }
            throw;
        }
    }

    private void MoveAside()
    {
        if (File.Exists(path))
        {
            var date = DateTime.Now.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
            File.Move(path, Path.Combine(Path.GetDirectoryName(path)!,
                $"{Path.GetFileNameWithoutExtension(path)} unread {date}{Path.GetExtension(path)}"));
        }
        _isUnread = false;
    }
}
