using System.Text;

namespace Syno.SyCo.Services.Storage;

/// <summary>What reading a list of entries to mark gave.</summary>
internal abstract record MarkListRead
{
    /// <param name="Lines">The list's lines that are not empty, in its order.</param>
    internal sealed record Loaded(string[] Lines) : MarkListRead;

    /// <param name="Reason">Windows' reason, in the language of Windows.</param>
    internal sealed record Unreadable(string Reason) : MarkListRead;

    /// <summary>Longer than <see cref="MarkListFile.MaxBytes"/>, or more lines than <see cref="MarkListFile.MaxLines"/>.</summary>
    internal sealed record TooLarge : MarkListRead;

    /// <summary>The list holds a NUL character, which no text of names holds: it is a program, a picture or the like.</summary>
    internal sealed record NotText : MarkListRead;

    internal sealed record NoNames : MarkListRead;
}

/// <summary>
/// A list of entries to mark, one to a line. pSyCo writes UTF-8 with a byte-order mark. It reads UTF-8, UTF-16, which
/// Total Commander writes, and ANSI. A list comes from anywhere, so its size and its line count are bounded.
/// </summary>
internal static class MarkListFile
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal const int MaxLines = 1_000_000;
    internal const string Extension = ".txt";

    internal static MarkListRead Read(string path)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxBytes)
                return new MarkListRead.TooLarge();
            bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new MarkListRead.Unreadable(error.Message);
        }
        return Parse(FileText.Decode(bytes));
    }

    /// <summary>The lines of a list, as the clipboard or a file gives it: empty lines are left out, and / reads as \.</summary>
    internal static MarkListRead Parse(string text)
    {
        if (text.Length > MaxBytes)
            return new MarkListRead.TooLarge();
        if (text.Contains('\0'))
            return new MarkListRead.NotText();
        List<string> lines = [];
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            // A byte-order mark that a program wrote inside the text reads as U+FEFF.
            // Some programs end a folder's name with a separator.
            var name = line.AsSpan().TrimStart('﻿').TrimEnd().TrimEnd(@"\/");
            if (name.IsEmpty)
                continue;
            if (lines.Count == MaxLines)
                return new MarkListRead.TooLarge();
            lines.Add(name.ToString().Replace('/', '\\'));
        }
        return lines.Count == 0 ? new MarkListRead.NoNames() : new MarkListRead.Loaded([.. lines]);
    }

    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Windows refused to write the file.</exception>
    internal static void Write(string path, IEnumerable<string> lines) => SavedFile.Replace(path, stream =>
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        foreach (var line in lines)
            writer.WriteLine(line);
    });
}
