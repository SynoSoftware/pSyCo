using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>What Unpack asks: where the entries go and what happens to files already there.</summary>
/// <param name="Archives">The archive files that unpack whole, or the one open archive that a copy out reads.</param>
/// <param name="Entries">The marked entries of an open archive; empty when whole archives unpack.</param>
/// <param name="Destination">The folder offered: the other panel's.</param>
internal sealed record UnpackPrompt(ImmutableArray<string> Archives, ImmutableArray<string> Entries, string Destination)
{
    /// <summary>Several whole archives can each go into a folder named after the archive, as Total Commander offers. It is
    /// on unless the person says otherwise, so their entries do not mix in one folder.</summary>
    internal bool OffersOwnFolders => Entries.IsEmpty && Archives.Length > 1;
}

/// <param name="Destination">As typed. Empty unpacks next to each archive; a relative path is read from the folder offered.</param>
/// <param name="Mask">Files to unpack, for whole archives and for entries of an open archive alike, as in Total Commander;
/// null takes every entry.</param>
internal sealed record UnpackOptions(string Destination, ExistingFiles Policy, bool EachIntoOwnFolder, NameMask? Mask);

/// <summary>What Pack asks: the new archive's path and format.</summary>
/// <param name="Target">The archive offered: in the other panel's folder, named after the single entry or the source folder.</param>
internal sealed record PackPrompt(string Folder, ImmutableArray<FolderEntry> Entries, string Target)
{
    /// <returns>The archive's full path; null when <paramref name="text"/> names no file.</returns>
    internal string? ReadTarget(string text) => TypedPath.File(text, Target);

    /// <returns>The typed path with the extension of <paramref name="format"/>; the text as it is when it ends in no name.</returns>
    internal static string WithFormat(string text, ArchiveFormat format)
    {
        var path = TypedPath.Unquoted(text);
        var name = Path.GetFileName(path);
        return name.Length == 0 ? text : path[..^name.Length] + ArchiveNames.WithFormat(name, format);
    }
}

/// <param name="Target">As typed; a relative path is read from the folder of the archive offered.</param>
/// <param name="EachIntoOwnArchive">Each entry goes into an archive of its own, named after it, in the target's folder.</param>
internal sealed record PackOptions(string Target, ArchiveFormat Format, bool EachIntoOwnArchive);

/// <summary>The questions that Unpack, Pack and the archives' passwords ask the person.</summary>
internal sealed record ArchiveQuestions(Func<UnpackPrompt, Task<UnpackOptions?>> ConfirmUnpack,
    Func<PackPrompt, Task<PackOptions?>> ConfirmPack, Func<PasswordPrompt, Task<string?>> RequestPassword);

internal sealed partial class Operations
{
    private readonly Archives _archives = new();

    /// <summary>Null leaves Unpack, Pack and copying out of archives without their questions, so they do nothing.</summary>
    internal ArchiveQuestions? ArchiveQuestions { get; init; }

    /// <summary>Unpacks each marked archive of the panel, as Alt+F9 does: one question, the passwords, then one operation
    /// for all archives. Search results unpack each archive from its own folder. An archive that cannot open is left out
    /// and reported, and the others still unpack.</summary>
    internal Task UnpackAsync(Tab tab)
    {
        if (ArchiveQuestions is not { } questions || tab.CaptureSelection() is not { } snapshot ||
            snapshot is FolderSnapshot { Folder.Archive: not null })
            return Task.CompletedTask;
        ImmutableArray<string> archives = [.. snapshot.SelectedRows(_closing.Token)
            .Where(static row => !row.Entry.IsDirectory && ArchiveNames.Opens(row.Name))
            .Select(static row => Path.Join(row.Folder, row.Name))];
        if (archives.IsEmpty)
            return showFailure(Strings.Get("operations", "select_archives_to_unpack"));

        var prompt = new UnpackPrompt(archives, [], commander.DefaultDestination);
        return AskAndStartAsync(async token =>
        {
            if (await questions.ConfirmUnpack(prompt) is not { } options)
                return null;
            return async (session, observe) =>
            {
                List<string> problems = [];
                var selections = ImmutableArray.CreateBuilder<ExtractSelection>(prompt.Archives.Length);
                foreach (var path in prompt.Archives)
                {
                    if (token.IsCancellationRequested)
                        return;
                    var name = Path.GetFileName(path);
                    if (UnpackDestination(options.Destination, prompt.Destination, path) is not { } root)
                    {
                        await showFailure(Strings.Get("operations", "invalid_destination"));
                        return;
                    }
                    var opened = await OpenArchiveAsync(path, questions.RequestPassword, token);
                    if (opened.Archive is not { } archive)
                    {
                        problems.Add(opened.Problem);
                        continue;
                    }
                    var names = await ReadRootNamesAsync(archive, token);
                    if (names.IsEmpty)
                    {
                        problems.Add(Strings.Format("operations", "archive_empty", name));
                        continue;
                    }
                    var destination = options.EachIntoOwnFolder ? Path.Join(root, ArchiveNames.FolderName(name)) : root;
                    if (await CreateFolderAsync(destination, token) is { } problem)
                    {
                        problems.Add(problem);
                        continue;
                    }
                    selections.Add(new ExtractSelection(archive, string.Empty, names, destination, options.Policy) { Mask = options.Mask });
                }
                if (selections.Count != 0 && !token.IsCancellationRequested)
                {
                    var started = selections.DrainToImmutable();
                    observe(await Task.Run(() => new ExtractActivity(session.StartExtract(started, token),
                        SourceFolder.CommonFolder(started.Select(static selection => selection.Destination)))
                    {
                        Source = SourceFolder.CommonFolder(started.Select(static selection => selection.Archive.Path)),
                        Subject = new OperationSubject(Path.GetFileName(started[0].Archive.Path), started.Length - 1)
                    }, token));
                }
                if (problems.Count != 0 && !token.IsCancellationRequested)
                    await showFailure(problems.Count == 1 ? problems[0]
                        : Strings.Format("operations", "archives_not_unpacked", problems.Count, prompt.Archives.Length, problems[0]));
            };
        });
    }

    /// <summary>Tests each marked archive of the panel, as Alt+Shift+F9 does: one operation for each archive, which reads
    /// every file and reports the damaged ones. An archive that cannot open is left out, and the others are tested.</summary>
    internal Task TestArchivesAsync(Tab tab)
    {
        if (ArchiveQuestions is not { } questions || tab.CaptureSelection() is not { } snapshot ||
            snapshot is FolderSnapshot { Folder.Archive: not null })
            return Task.CompletedTask;
        ImmutableArray<string> archives = [.. snapshot.SelectedRows(_closing.Token)
            .Where(static row => !row.Entry.IsDirectory && ArchiveNames.Opens(row.Name))
            .Select(static row => Path.Join(row.Folder, row.Name))];
        if (archives.IsEmpty)
            return showFailure(Strings.Get("operations", "select_archives_to_test"));

        return AskAndStartAsync(token => Task.FromResult<Func<FileOperations, Action<OperationActivity>, Task>?>(
            async (session, observe) =>
            {
                List<string> problems = [];
                foreach (var path in archives)
                {
                    if (token.IsCancellationRequested)
                        return;
                    var opened = await OpenArchiveAsync(path, questions.RequestPassword, token);
                    if (opened.Archive is not { } archive)
                    {
                        problems.Add(opened.Problem);
                        continue;
                    }
                    observe(await Task.Run(() => new ArchiveTestActivity(session.StartTestArchive(archive, token))
                    {
                        Source = path, Subject = OperationSubject.OfPath(path)
                    }, token));
                }
                if (problems.Count != 0 && !token.IsCancellationRequested)
                    await showFailure(problems.Count == 1 ? problems[0]
                        : Strings.Format("operations", "archives_not_tested", problems.Count, archives.Length, problems[0]));
            }));
    }

    /// <summary>Copies the marked entries of the open archive out, as F5 in an archive folder does: the Unpack question,
    /// then one operation. The engine keeps every stored name inside the destination.</summary>
    private async Task CopyOutAsync(Tab tab)
    {
        if (ArchiveQuestions is not { } questions ||
            tab.CaptureSelection() is not FolderSnapshot { Folder.Archive: { } archive } snapshot)
            return;
        var folder = snapshot.Folder.ArchiveFolder;
        var prompt = new UnpackPrompt([archive.Path], [.. snapshot.SelectedRows(_closing.Token).Select(static row => row.Name)],
            commander.DefaultDestination);
        if (prompt.Entries.IsEmpty)
            return;

        // The copy of an archive inside another stays while the question is open, even when the panel moves on.
        using var kept = archive.Keep();
        await AskAndStartAsync(async token =>
        {
            if (await questions.ConfirmUnpack(prompt) is not { } options)
                return null;
            // Next to the archive file on disk, for an archive inside another too.
            if (UnpackDestination(options.Destination, prompt.Destination, archive.DiskPath) is not { } destination)
            {
                await showFailure(Strings.Get("operations", "invalid_destination"));
                return null;
            }
            return async (session, observe) =>
            {
                if (await CreateFolderAsync(destination, token) is { } problem)
                {
                    await showFailure(problem);
                    return;
                }
                var selection = new ExtractSelection(archive, folder, prompt.Entries, destination, options.Policy) { Mask = options.Mask };
                observe(await Task.Run(() => new ExtractActivity(session.StartExtract([selection], token), destination)
                {
                    Source = archive.Path, Subject = OperationSubject.OfPath(archive.Path)
                }, token));
            };
        });
    }

    /// <summary>Packs the marked entries of the panel's folder, as Alt+F5 does: one question, then one operation that writes
    /// the archive, or one archive for each entry when each goes into its own archive.</summary>
    internal Task PackAsync(Tab tab)
    {
        if (ArchiveQuestions is not { } questions || tab.CaptureSelection() is not FolderSnapshot { Folder.Archive: null } snapshot)
            return Task.CompletedTask;
        ImmutableArray<FolderEntry> entries = [.. snapshot.SelectedRows(_closing.Token).Select(static row => row.Entry)];
        if (entries.IsEmpty)
            return Task.CompletedTask;

        var source = snapshot.Folder.Listing.Reference;
        var name = entries is [var single] ? ArchiveNames.ArchiveName(single.Name, single.IsDirectory, ArchiveFormat.Zip)
            : ArchiveNames.ArchiveName(Path.GetFileName(source.Path) is { Length: > 0 } folderName ? folderName
                : Strings.Get("operations", "archive_name"),
                isFolder: true, ArchiveFormat.Zip);
        var offered = commander.DefaultDestination;
        var prompt = new PackPrompt(source.Path, entries, Path.Join(offered.Length == 0 ? source.Path : offered, name));
        return AskAndStartAsync(async token =>
        {
            if (await questions.ConfirmPack(prompt) is not { } options)
                return null;
            if (prompt.ReadTarget(options.Target) is not { } target)
            {
                await showFailure(Strings.Get("operations", "invalid_archive_path"));
                return null;
            }
            var folder = Path.GetDirectoryName(target)!;
            var separate = options.EachIntoOwnArchive && entries.Length > 1;
            ImmutableArray<ArchiveCreation> creations = separate
                ? [.. entries.Select(entry => new ArchiveCreation(source, [entry],
                    Path.Join(folder, ArchiveNames.ArchiveName(entry.Name, entry.IsDirectory, options.Format)), options.Format))]
                : [new ArchiveCreation(source, entries, target, options.Format)];
            return async (session, observe) =>
            {
                if (await CreateFolderAsync(folder, token) is { } problem)
                {
                    await showFailure(problem);
                    return;
                }
                observe(await Task.Run(() => new PackActivity(session.StartCreateArchive(creations, token), separate ? folder : target)
                {
                    Source = source.Path, Subject = OperationSubject.Of(entries)
                }, token));
            };
        });
    }

    /// <summary>
    /// Holds the window's one question while <paramref name="ask"/> asks, then starts the operations it returns. Each
    /// operation shows in File operations as soon as it starts, so a slow archive does not hide the others.
    /// </summary>
    /// <param name="ask">Asks the person; returns how to start the operations, or null when the person cancelled.</param>
    private async Task AskAndStartAsync(
        Func<CancellationToken, Task<Func<FileOperations, Action<OperationActivity>, Task>?>> ask)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming)
            return;
        try
        {
            Func<FileOperations, Action<OperationActivity>, Task>? start;
            _confirming = true;
            try
            {
                start = await ask(token);
            }
            finally
            {
                _confirming = false;
            }
            if (start is null || token.IsCancellationRequested)
                return;
            var session = (await RestoreSessionAsync()).Operations;
            await start(session, activity =>
                _ = Work.ObserveAsync(ObserveAsync(activity, session, [new FolderReference(activity.Source ?? string.Empty)], token)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure(Strings.Get("operations", "recovery_folder_failed"));
        }
    }

    /// <returns>The folder that receives the entries of <paramref name="archive"/>: next to it when the text is empty, as
    /// Total Commander does; null when the text is not a valid path.</returns>
    internal static string? UnpackDestination(string text, string offered, string archive)
    {
        var next = Path.GetDirectoryName(archive)!;
        return string.IsNullOrWhiteSpace(text) ? next : TypedPath.Folder(text, offered.Length == 0 ? next : offered);
    }

    /// <returns>Null when the folder exists or was created; otherwise what to tell the person.</returns>
    private static async Task<string?> CreateFolderAsync(string folder, CancellationToken token)
    {
        var failure = await Task.Run<Exception?>(() =>
        {
            try
            {
                Directory.CreateDirectory(folder);
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return error;
            }
        }, token);
        return failure is null ? null : Strings.Format("operations", "create_folder_failed", folder, failure.Message);
    }

    /// <summary>Reads the archive's catalog on a worker. It asks for the password, and again after a wrong one, until
    /// the archive opens or the person cancels; the password then stays only with the opened archive.</summary>
    private async Task<ArchiveAccess> OpenArchiveAsync(string path, Func<PasswordPrompt, Task<string?>> ask, CancellationToken token)
    {
        var name = Path.GetFileName(path);
        string? password = null;
        while (true)
        {
            var result = await _archives.OpenAsync(path, password, token);
            switch (result)
            {
                case ArchiveOpening.Opened opened:
                    return new(opened.Archive, password, string.Empty);
                case ArchiveOpening.NeedsPassword or ArchiveOpening.WrongPassword:
                    password = await ask(new PasswordPrompt(path, result is ArchiveOpening.WrongPassword));
                    if (password is null)
                        return new(null, null, Strings.Format("operations", "archive_needs_password", name)) { Cancelled = true };
                    break;
                case ArchiveOpening.NotArchive:
                    return new(null, null, Strings.Format("operations", "not_an_archive", name));
                case ArchiveOpening.Failed failed:
                    return new(null, null, Strings.Format("operations", "archive_read_failed", name, failed.Error.Message));
                default:
                    return new(null, null, Strings.Format("operations", "archive_unreadable", name));
            }
        }
    }

    /// <summary>Asks for the password of an archive whose copy out continues after a restart.</summary>
    /// <returns>Null when the person cancels. An archive that cannot open now continues without a password, and the
    /// operation's report says why it failed.</returns>
    private async Task<ContinuePassword?> ReadPasswordAsync(string archive, CancellationToken token)
    {
        if (ArchiveQuestions is not { } questions)
            return new(null);
        var opened = await OpenArchiveAsync(archive, questions.RequestPassword, token);
        return opened.Cancelled ? null : new(opened.Password);
    }

    /// <summary>The names in the archive's root folder: Unpack of a whole archive selects all of them.</summary>
    private static async Task<ImmutableArray<string>> ReadRootNamesAsync(OpenedArchive archive, CancellationToken token)
    {
        await using var listing = await archive.ListAsync(string.Empty, token);
        return await Task.Run(() =>
        {
            var names = ImmutableArray.CreateBuilder<string>();
            for (var offset = 0; ; )
            {
                var page = listing.ReadPage(offset, FolderListing.PageLimit);
                foreach (var row in page.Rows.Span)
                    names.Add(row.Entry.Name);
                offset += page.Rows.Length;
                if (page.Rows.Length == 0 || offset >= page.Total)
                    return names.DrainToImmutable();
            }
        }, token);
    }

    /// <param name="Problem">What to tell the person when <paramref name="Archive"/> is null.</param>
    private sealed record ArchiveAccess(OpenedArchive? Archive, string? Password, string Problem)
    {
        internal bool Cancelled { get; init; }
    }

    private readonly record struct ContinuePassword(string? Password);
}
