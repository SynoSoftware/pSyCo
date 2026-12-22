using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>The answers that the next Create Checksum Files question starts with.</summary>
internal sealed record ChecksumChoices
{
    internal ChecksumKind Kind { get; init; } = ChecksumKind.Sha256;
    internal ChecksumFiles Files { get; init; }
    internal bool KeepsExtension { get; init; }
    internal bool AlwaysUtf8 { get; init; }
    internal bool UnixFormat { get; init; }
}

/// <summary>
/// The unfinished choices of one Create Checksum Files request. One checksum file that exists is replaced only after the
/// draft found that very file and said so with <see cref="Replaces"/>.
/// </summary>
internal sealed class ChecksumDraft
{
    private readonly ChecksumPrompt _prompt;
    private readonly Func<string, Task<bool>> _fileExists;
    private ChecksumKind _kind;
    private ChecksumFiles _files;
    // The text of each target stays while the other one shows.
    private string _file;
    private string _folder;
    // The full path the shown text names; null when it names none or no target is needed.
    private string? _path;
    // The one checksum file that was found on the disk.
    private string? _existing;

    /// <param name="fileExists">Reads whether a file exists, off the UI thread; null reads the disk.</param>
    internal ChecksumDraft(ChecksumPrompt prompt, ChecksumChoices choices, Func<string, Task<bool>>? fileExists = null)
    {
        _prompt = prompt;
        _fileExists = fileExists ?? (static path => Task.Run(() => File.Exists(path)));
        _kind = Kinds.Contains(choices.Kind) ? choices.Kind : ChecksumKind.Sha256;
        _files = choices.Files;
        _file = prompt.SinglePath(_kind);
        _folder = prompt.Folder.Path;
        KeepsExtension = choices.KeepsExtension;
        AlwaysUtf8 = choices.AlwaysUtf8;
        UnixFormat = choices.UnixFormat;
        ReadTarget();
    }

    /// <summary>The methods this Windows can compute.</summary>
    internal static ImmutableArray<ChecksumKind> Kinds { get; } =
        [.. Enum.GetValues<ChecksumKind>().Where(static kind => kind.IsSupported())];

    internal ChecksumKind Kind
    {
        get => _kind;
        set
        {
            if (value == _kind)
                return;
            // A name that still ends with the last method's extension takes the new one.
            var file = TypedPath.Unquoted(_file);
            if (file.EndsWith(_kind.Extension(), StringComparison.OrdinalIgnoreCase))
                _file = file[..^_kind.Extension().Length] + value.Extension();
            _kind = value;
            ReadTarget();
        }
    }

    internal ChecksumFiles Files
    {
        get => _files;
        set
        {
            if (value == _files)
                return;
            _files = value;
            // The same text names a file for one choice and a folder for the other.
            _path = null;
            ReadTarget();
        }
    }

    /// <summary>The checksum file for one file, or else the folder that the files go below.</summary>
    internal string Target
    {
        get => Files == ChecksumFiles.OneFile ? _file : _folder;
        set
        {
            if (value == Target || !NeedsTarget)
                return;
            if (Files == ChecksumFiles.OneFile)
                _file = value;
            else
                _folder = value;
            ReadTarget();
        }
    }

    internal bool KeepsExtension { get; set; }
    internal bool AlwaysUtf8 { get; set; }
    internal bool UnixFormat { get; set; }

    /// <summary>Whether the layouts that write many files replace the ones that exist.</summary>
    internal bool ReplacesMany { get; set; }

    internal bool NeedsTarget => Files != ChecksumFiles.EachFolder;
    internal bool CanCreate => !NeedsTarget || _path is not null;

    /// <summary>The one checksum file exists, so the request replaces it.</summary>
    internal bool Replaces => _existing is not null;

    /// <summary>The name of the file that <see cref="Replaces"/> speaks of.</summary>
    internal string? ExistingName => Path.GetFileName(_existing);

    internal ChecksumChoices Choices => new()
    {
        Kind = Kind, Files = Files, KeepsExtension = KeepsExtension, AlwaysUtf8 = AlwaysUtf8, UnixFormat = UnixFormat
    };

    internal event Action? Changed;

    /// <returns>Null while <see cref="CanCreate"/> is false.</returns>
    internal ChecksumCreation? ToCreation()
    {
        ChecksumLayout? layout = Files switch
        {
            ChecksumFiles.OneFile => _path is { } file ? new ChecksumLayout.Single(file) : null,
            ChecksumFiles.EachFile => _path is { } folder ? new ChecksumLayout.EachFile(folder, KeepsExtension) : null,
            _ => new ChecksumLayout.EachFolder()
        };
        return layout is null ? null : new ChecksumCreation(_prompt.Sources, Kind, layout)
        {
            AlwaysUtf8 = AlwaysUtf8,
            UnixFormat = UnixFormat,
            ReplaceExisting = Files == ChecksumFiles.OneFile ? Replaces : ReplacesMany,
        };
    }

    private void ReadTarget()
    {
        var path = Files switch
        {
            ChecksumFiles.OneFile => TypedPath.File(_file, _prompt.SinglePath(Kind)),
            ChecksumFiles.EachFile => TypedPath.Folder(_folder, _prompt.Folder.Path),
            _ => null
        };
        if (path is null || path != _path)
        {
            _path = path;
            // What was found belongs to the name before this one.
            _existing = null;
            if (path is not null && Files == ChecksumFiles.OneFile)
                _ = Work.ObserveAsync(FindExistingAsync(path));
        }
        Changed?.Invoke();
    }

    private async Task FindExistingAsync(string path)
    {
        if (!await _fileExists(path) || path != _path || Files != ChecksumFiles.OneFile)
            return;
        _existing = path;
        Changed?.Invoke();
    }
}
