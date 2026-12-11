namespace Syno.SyCo.Models;

/// <summary>The attribute letters in es's order, as gozler prints them, for the Attributes columns.</summary>
internal static class AttributeLetters
{
    // FileAttributes has no names for Unpinned (U), Pinned (P) and Recall on data access (M).
    private static readonly (char Letter, FileAttributes Attribute)[] Letters =
    [
        ('R', FileAttributes.ReadOnly), ('H', FileAttributes.Hidden), ('S', FileAttributes.System),
        ('D', FileAttributes.Directory), ('A', FileAttributes.Archive), ('V', FileAttributes.IntegrityStream),
        ('X', FileAttributes.NoScrubData), ('N', FileAttributes.Normal), ('T', FileAttributes.Temporary),
        ('L', FileAttributes.ReparsePoint), ('C', FileAttributes.Compressed), ('O', FileAttributes.Offline),
        ('I', FileAttributes.NotContentIndexed), ('E', FileAttributes.Encrypted),
        ('U', (FileAttributes)0x10_0000), ('P', (FileAttributes)0x8_0000), ('M', (FileAttributes)0x40_0000)
    ];

    internal static string Of(FileAttributes attributes)
    {
        Span<char> letters = stackalloc char[Letters.Length];
        var count = 0;
        foreach (var (letter, attribute) in Letters)
        {
            if ((attributes & attribute) != 0)
                letters[count++] = letter;
        }
        return new string(letters[..count]);
    }
}
