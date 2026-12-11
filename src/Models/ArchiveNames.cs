using Syno.Files;

namespace Syno.SyCo.Models;

/// <summary>The file names of archives: which ones Enter opens, and the names Pack and Unpack give.</summary>
internal static class ArchiveNames
{
    /// <summary>The formats Pack creates, in the order its question offers them. RAR is read only.</summary>
    internal static readonly ArchiveFormat[] Creatable = [ArchiveFormat.Zip, ArchiveFormat.SevenZip, ArchiveFormat.Tar, ArchiveFormat.TarGzip];

    // Longest first, so "a.tar.gz" loses ".tar.gz" and not ".gz".
    private static readonly string[] Extensions = [".tar.gz", ".zip", ".7z", ".rar", ".tar", ".tgz"];

    /// <summary>Whether Enter opens the file as an archive folder. The content decides the format; a file with one of
    /// these extensions that holds something else opens with its program.</summary>
    internal static bool Opens(string name) => ExtensionOf(name) is not null;

    /// <summary>The name without its archive extension, such as "photos" for photos.tar.gz: the folder that Unpack
    /// makes for each archive, as Total Commander does.</summary>
    internal static string FolderName(string name) =>
        ExtensionOf(name) is { } extension && name.Length > extension.Length ? name[..^extension.Length]
            : Strings.Format("panel", "unpack_folder", name);

    /// <summary>The archive name Pack offers for <paramref name="name"/>: a file's name without its extension, or a
    /// folder's whole name, with the format's extension.</summary>
    internal static string ArchiveName(string name, bool isFolder, ArchiveFormat format)
    {
        var stem = isFolder ? name : Path.GetFileNameWithoutExtension(name);
        return (stem.Length == 0 ? name : stem) + Extension(format);
    }

    internal static string Extension(ArchiveFormat format) => format switch
    {
        ArchiveFormat.Zip => ".zip",
        ArchiveFormat.SevenZip => ".7z",
        ArchiveFormat.Tar => ".tar",
        ArchiveFormat.TarGzip => ".tgz",
        _ => ".rar"
    };

    internal static string Label(ArchiveFormat format) => format switch
    {
        ArchiveFormat.Zip => "ZIP",
        ArchiveFormat.SevenZip => "7z",
        ArchiveFormat.Tar => "TAR",
        ArchiveFormat.TarGzip => Strings.Get("panel", "format_tar_gzip"),
        _ => "RAR"
    };

    /// <summary>Gives <paramref name="name"/> the extension of <paramref name="format"/> in place of an archive extension
    /// it has, so changing the format in Pack's question changes the name.</summary>
    internal static string WithFormat(string name, ArchiveFormat format) =>
        (ExtensionOf(name) is { } extension && name.Length > extension.Length ? name[..^extension.Length] : name) + Extension(format);

    private static string? ExtensionOf(string name)
    {
        foreach (var extension in Extensions)
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return extension;
        }
        return null;
    }
}
