using System.Collections.Immutable;

namespace Syno.Files;

/// <summary>Checks for names present in a captured directory listing.</summary>
public delegate bool RenameNameLookup(string directory, string name);

public sealed partial class RenameRule
{
    private sealed class PreviewNames(RenameNameLookup? known, CancellationToken token)
    {
        private readonly Dictionary<string, PreviewDirectory?> _directories = new(StringComparer.OrdinalIgnoreCase);

        internal PreviewDirectory? Source(string requested)
        {
            if (_directories.TryGetValue(requested, out var directory))
                return directory;
            directory = EntryEdits.NormalizeParent(requested) is { } path ? Directory(path) : null;
            _directories.TryAdd(requested, directory);
            return directory;
        }

        internal void Place(ImmutableArray<RenameRow> rows, ImmutableArray<RenameName>.Builder outcomes)
        {
            for (var index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (outcomes[index] is not RenameName.Changed)
                    continue;
                for (int? next = index; next is { } row; next = Place(row, rows[row], outcomes))
                    token.ThrowIfCancellationRequested();
            }
        }

        private int? Place(int index, RenameRow row, ImmutableArray<RenameName>.Builder outcomes)
        {
            var requested = outcomes[index] is RenameName.Numbered numbered
                ? numbered.RequestedPath : ((RenameName.Changed)outcomes[index]).RelativePath;
            var source = Source(row.Parent)!;
            var (target, leaf) = Resolve(source, requested);

            if (target == source && leaf == row.Entry.Name)
                outcomes[index] = new RenameName.Unchanged();
            else if (leaf.Length > target.MaximumLength)
                outcomes[index] = new RenameName.Invalid(RenameNameError.InvalidPath);
            else if (target.Claim(leaf, index))
            {
                if (outcomes[index] is RenameName.Numbered)
                    outcomes[index] = new RenameName.Changed(requested);
                return null;
            }
            else if (target.Number(leaf, row.Entry.IsDirectory, index, token) is { } available)
            {
                outcomes[index] = new RenameName.Numbered(string.Concat(requested.AsSpan(0, requested.Length - leaf.Length), available), requested);
                return null;
            }
            else
                outcomes[index] = new RenameName.Invalid(RenameNameError.NumberingUnavailable);

            // A row that keeps its name can displace an earlier claim to that name.
            return row.Step is { } step ? Keep(source, step) : source.Hold(row.Entry.Name);
        }

        /// <summary>Holds the name that earlier steps gave a row the rule cannot name, which the row keeps.</summary>
        /// <returns>The row whose claim to that name it displaced.</returns>
        internal int? Keep(PreviewDirectory source, string step)
        {
            var (target, leaf) = Resolve(source, step);
            return target.Hold(leaf);
        }

        /// <summary>The directory and the name that a path below <paramref name="source"/> names.</summary>
        private (PreviewDirectory Target, string Leaf) Resolve(PreviewDirectory source, string relative)
        {
            var separator = relative.LastIndexOf('\\');
            return separator < 0 ? (source, relative) : (Destination(source, relative.AsSpan(0, separator)), relative[(separator + 1)..]);
        }

        private PreviewDirectory Destination(PreviewDirectory source, ReadOnlySpan<char> relative)
        {
            var parent = source.Path;
            while (relative.StartsWith(@"..\"))
            {
                parent = Path.GetDirectoryName(parent)!;
                relative = relative[3..];
            }
            return Directory(relative.SequenceEqual("..") ? Path.GetDirectoryName(parent)! : Path.Join(parent, relative));
        }

        private PreviewDirectory Directory(string path)
        {
            path = Path.TrimEndingDirectorySeparator(path);
            if (_directories.TryGetValue(path, out var directory))
                return directory!;
            directory = new(path, known);
            _directories.Add(path, directory);
            return directory;
        }
    }

    private sealed class PreviewDirectory(string path, RenameNameLookup? known)
    {
        private readonly HashSet<string> _vacated = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int?> _claimed = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, int>? _files;
        private Dictionary<string, int>? _folders;

        internal string Path { get; } = path;
        internal int MaximumLength { get; } = Math.Min(MaxComponentLength,
            MaxPathLength - path.Length - (System.IO.Path.EndsInDirectorySeparator(path) ? 0 : 1));

        internal void Capture(string name, bool vacates)
        {
            if (vacates)
                _vacated.Add(name);
            else
                Hold(name);
        }

        internal int? Hold(string name)
        {
            _claimed.TryGetValue(name, out var row);
            _claimed[name] = null;
            return row;
        }

        internal bool Claim(string name, int row)
        {
            if (!_claimed.TryAdd(name, row))
                return false;
            if (_vacated.Contains(name) || known?.Invoke(Path, name) != true)
                return true;
            _claimed[name] = null;
            return false;
        }

        internal string? Number(string requested, bool isDirectory, int row, CancellationToken token)
        {
            var next = isDirectory ? _folders ??= new(StringComparer.OrdinalIgnoreCase)
                : _files ??= new(StringComparer.OrdinalIgnoreCase);
            var split = WindowsPath.ExtensionStart(requested, isDirectory);
            for (var number = next.GetValueOrDefault(requested, 2); number < int.MaxValue; number++)
            {
                token.ThrowIfCancellationRequested();
                var candidate = WindowsPath.NumberedName(requested.AsSpan(0, split), requested.AsSpan(split), number);
                if (candidate.Length > MaximumLength)
                {
                    next[requested] = number;
                    return null;
                }
                if (!Claim(candidate, row))
                    continue;
                next[requested] = number + 1;
                return candidate;
            }
            next[requested] = int.MaxValue;
            return null;
        }
    }
}
