using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>A line of the folder grid: a folder with the problems at any depth below it, or one problem.</summary>
/// <remarks>The table reads <see cref="Key"/>, <see cref="Children"/> and <see cref="IsExpanded"/> on its worker.</remarks>
public sealed class ProblemFolder : INotifyPropertyChanged
{
    private readonly ImmutableArray<Problem> _all;
    private readonly int _start;
    private readonly int[] _counts = new int[ProblemsSnapshot.ReasonCount];
    private volatile bool _isExpanded;

    /// <param name="all">The problems of every line, where each folder's stand together from <paramref name="start"/>.</param>
    private ProblemFolder(string path, string name, ImmutableArray<Problem> all, int start, int count, ImmutableArray<ProblemFolder> children)
    {
        Path = path;
        Label = name;
        Children = children;
        Count = count;
        _all = all;
        _start = start;
        foreach (var problem in Problems)
            _counts[(int)problem.Reason]++;
    }

    public string Path { get; }

    /// <summary>The folder's name after the names of the folders that hold nothing but it, or the file's name.</summary>
    private string Label { get; }

    /// <summary>The first part of the label: the folders that hold nothing but this one.</summary>
    public string Above => Label[..(Label.LastIndexOf('\\') + 1)];
    public string Name => Label[Above.Length..];

    internal ImmutableArray<ProblemFolder> Children { get; }

    /// <summary>The problem that the line shows; null for a folder.</summary>
    internal Problem? File { get; private init; }

    internal int Count { get; }

    /// <summary>A folder that failed is a problem and can hold others, and a report can name one path twice, so the path alone does
    /// not name a line.</summary>
    internal (string Path, ProblemKey? File) Key => (Path, File?.Key);

    /// <summary>The problems below the folder, or the line's own.</summary>
    internal ReadOnlySpan<Problem> Problems => _all.AsSpan(_start, Count);

    internal bool IsExpanded { get => _isExpanded; set => _isExpanded = value; }

    public string CountText => File is null ? Count.ToString("N0", CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>The width of the bar that shows how much of all problems lies in the folder; 0 for the line that holds all.</summary>
    public double Share => File is not null || Count == _all.Length ? 0 : Math.Max(2, 44.0 * Count / _all.Length);

    /// <summary>The one reason that the person chose in this line; null while the line is chosen whole or not at all.</summary>
    internal ProblemReason? ChosenReason
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(ChosenReason)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal int CountOf(ProblemReason reason) => _counts[(int)reason];

    // The table and UI Automation read a row's name from it.
    public override string ToString() => File?.ToString() ?? OperationText.Join(Label, Strings.FormatCount("operations", "files", Count));

    /// <summary>Builds the lines for the problems. A folder that holds nothing but one other folder shares its line.</summary>
    /// <returns>The folder that holds all of them, or a line for each drive when no folder does.</returns>
    internal static ImmutableArray<ProblemFolder> Build(ImmutableArray<Problem> problems)
    {
        var top = new Node(string.Empty, string.Empty);
        foreach (var problem in problems)
        {
            var node = top;
            var isShare = problem.Folder.StartsWith(@"\\", StringComparison.Ordinal);
            foreach (var part in problem.Folder.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                node = node.Below(isShare && ReferenceEquals(node, top) ? @"\\" + part : part);
            node.Files.Add(problem);
        }
        top.Sort();

        var ordered = ImmutableArray.CreateBuilder<Problem>(problems.Length);
        top.AddTo(ordered);
        var start = 0;
        return top.BuildChildren(ordered.MoveToImmutable(), ref start);
    }

    /// <summary>The folders to open so that the page is filled: those with the most problems first, as far as their lines have
    /// room.</summary>
    internal static HashSet<string> OpenWhatFits(ImmutableArray<ProblemFolder> rows, int room)
    {
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shown = rows.Length;
        var folders = new PriorityQueue<ProblemFolder, int>();
        Offer(rows);
        while (folders.TryDequeue(out var folder, out _))
        {
            // The one folder that holds everything says nothing while it is closed.
            var holdsAll = rows is [var only] && ReferenceEquals(only, folder);
            if (!holdsAll && shown + folder.Children.Length > room)
                continue;
            open.Add(folder.Path);
            shown += folder.Children.Length;
            Offer(folder.Children);
        }
        return open;

        void Offer(ImmutableArray<ProblemFolder> lines)
        {
            foreach (var line in lines)
            {
                if (line.File is null)
                    folders.Enqueue(line, -line.Count);
            }
        }
    }

    private sealed class Node(string path, string name)
    {
        private readonly Dictionary<string, Node> _below = new(StringComparer.OrdinalIgnoreCase);
        private Node[] _folders = [];

        internal List<Problem> Files { get; } = [];

        internal Node Below(string part)
        {
            if (!_below.TryGetValue(part, out var node))
                _below.Add(part, node = new(path.Length == 0 ? part : path + '\\' + part, part));
            return node;
        }

        private string Name => name;

        internal void Sort()
        {
            _folders = [.. _below.Values.OrderBy(static node => node.Name, StringComparer.CurrentCultureIgnoreCase)];
            // The sort keeps the order in which files of one reason came.
            var files = Files.OrderBy(static problem => problem.Reason).ToArray();
            Files.Clear();
            Files.AddRange(files);
            foreach (var folder in _folders)
                folder.Sort();
        }

        internal void AddTo(ImmutableArray<Problem>.Builder ordered)
        {
            foreach (var folder in _folders)
                folder.AddTo(ordered);
            ordered.AddRange(Files);
        }

        /// <param name="start">The place in <paramref name="all"/> of the next line's first problem, in the order of
        /// <see cref="AddTo"/>.</param>
        internal ImmutableArray<ProblemFolder> BuildChildren(ImmutableArray<Problem> all, ref int start)
        {
            var children = ImmutableArray.CreateBuilder<ProblemFolder>(_folders.Length + Files.Count);
            foreach (var folder in _folders)
                children.Add(folder.Build(all, ref start));
            foreach (var file in Files)
                children.Add(new(file.FullPath, file.Name, all, start++, 1, []) { File = file });
            return children.MoveToImmutable();
        }

        private ProblemFolder Build(ImmutableArray<Problem> all, ref int start)
        {
            if (Files.Count == 0 && _folders is [var only])
            {
                var joined = only.Build(all, ref start);
                return new(joined.Path, name + '\\' + joined.Label, all, joined._start, joined.Count, joined.Children);
            }
            var first = start;
            var children = BuildChildren(all, ref start);
            return new(path, name, all, first, start - first, children);
        }
    }
}
