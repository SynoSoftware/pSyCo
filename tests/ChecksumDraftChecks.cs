using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.ViewModels;

/// <summary>Create Checksum Files replaces a file only when the dialog said that this very file exists.</summary>
static class ChecksumDraftChecks
{
    private const string Folder = @"C:\Work";
    private static readonly string Old = Path.Join(Folder, "old.sha256");

    internal static void Check()
    {
        var entry = new FolderEntry("old.txt", FileAttributes.Archive, 1, null);
        var folder = new FolderReference(Folder);
        var prompt = new ChecksumPrompt(folder, [entry], [new SourceFolder(folder, [entry])]);
        var late = new TaskCompletionSource<bool>();
        var draft = new ChecksumDraft(prompt, new ChecksumChoices(), path => path == Old ? Task.FromResult(true)
            : path.EndsWith(".sha256", StringComparison.Ordinal) ? late.Task : Task.FromResult(false));
        Check(draft.Target == Old && draft.Replaces && draft.ToCreation() is { ReplaceExisting: true },
            "The dialog did not offer to replace the checksum file that exists.");

        draft.Target = "new.sha256";
        Check(!draft.Replaces && draft.ToCreation() is { ReplaceExisting: false, Layout: ChecksumLayout.Single { Path: @"C:\Work\new.sha256" } },
            "After a new name, Create would replace a file that nobody was asked about.");

        draft.Target = "other.md5";
        late.SetResult(true);
        Check(!draft.Replaces, "A late answer for the name before turned Replace on for this one.");

        draft.Target = Old;
        draft.Kind = ChecksumKind.Md5;
        Check(draft.Target == Path.Join(Folder, "old.md5") && !draft.Replaces, "The new method did not change the file's extension, or kept Replace.");
        draft.Target = @"""C:\Work\quoted.md5""";
        draft.Kind = ChecksumKind.Sha1;
        Check(draft.Target == @"C:\Work\quoted.sha", "SHA-1 sums would go into a file that is named as MD5.");
        draft.Target = "bad?.md5";
        Check(!draft.CanCreate && draft.ToCreation() is null, "A name that Windows does not allow could start the Create.");
        draft.Files = ChecksumFiles.EachFolder;
        Check(draft.CanCreate && draft.ToCreation() is { ReplaceExisting: false, Layout: ChecksumLayout.EachFolder },
            "One file in each folder needed a target, or replaced files without the check box.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
