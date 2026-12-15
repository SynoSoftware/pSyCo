using Syno.Files;
using Syno.SyCo.ViewModels;

/// <summary>The one grouping of selected results that the Search page and a panel's results both use for the Delete question.</summary>
static class ResultSelectionChecks
{
    internal static void Check()
    {
        ResultSelection.Builder builder = new();
        Require(builder.Build() is null, "A builder with nothing added did not return null.");

        var sized = new FolderEntry("a.txt", FileAttributes.Archive, 10, null);
        var unsized = new FolderEntry("b.txt", FileAttributes.Hidden, null, null);
        var directory = new FolderEntry("sub", FileAttributes.Directory, null, null);
        var other = new FolderEntry("c.txt", FileAttributes.ReadOnly, 5, null);
        builder.Add(@"C:\one", sized);
        builder.Add(@"C:\two", other);
        builder.Add(@"c:\ONE", unsized);
        builder.Add(@"C:\one", directory);

        var selection = builder.Build();
        Require(selection is not null, "A builder with entries returned null.");
        Require(selection!.Folders.Select(static source => source.Folder.Path).SequenceEqual([@"C:\one", @"C:\two"]),
            "The folders were not grouped in order of first entry, ignoring case.");
        Require(selection.Folders[0].Entries.SequenceEqual([sized, unsized, directory]) &&
            selection.Folders[1].Entries.SequenceEqual([other]), "A folder did not hold its entries in order.");
        Require(selection.Entries.SequenceEqual([sized, other, unsized, directory]), "The entries were not kept in the order added.");
        Require(selection.Attributes == (FileAttributes.Archive | FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Directory),
            "The attributes were not combined.");
        Require(selection.Files == 3 && selection.UnknownSizes == 1 && selection.Bytes == 15,
            "The file count, the unknown sizes or the byte total was wrong.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
