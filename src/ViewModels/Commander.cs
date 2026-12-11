using System.Collections.Immutable;
using System.ComponentModel;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

public sealed class Commander : INotifyPropertyChanged
{
    private ReadCancellation? _comparison;

    public Commander(ViewState state, Engine engine)
    {
        ActiveSide = state.ActiveSide;
        ShowHiddenFiles = state.ShowHiddenFiles;
        Favorites = state.Favorites;
        Left = new(engine, state.LeftFolder ?? string.Empty, state.LeftRecent, () => ShowHiddenFiles)
        {
            Sort = state.LeftSort, Columns = state.LeftColumns
        };
        Right = new(engine, state.RightFolder ?? string.Empty, state.RightRecent, () => ShowHiddenFiles)
        {
            Sort = state.RightSort, Columns = state.RightColumns
        };
    }

    public Side ActiveSide { get; private set; }
    public Tab Left { get; private set; }
    public Tab Right { get; private set; }
    public string LeftFolder => Left.Path;
    public string RightFolder => Right.Path;
    internal Tab ActiveTab => Tab(ActiveSide);
    internal bool ShowHiddenFiles { get; private set; }
    internal ImmutableArray<string> Favorites { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event EventHandler? PanelsSwapped;

    public Tab Tab(Side side) => side == Side.Left ? Left : Right;
    internal Side SideOf(Tab tab) => ReferenceEquals(tab, Left) ? Side.Left : Side.Right;

    internal void ObserveOperations(Operations operations)
    {
        Left.ObserveOperations(operations);
        Right.ObserveOperations(operations);
    }

    public void Activate(Side side)
    {
        if (ActiveSide == side)
            return;

        ActiveSide = side;
        PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    public void SwitchSide() => Activate(ActiveSide == Side.Left ? Side.Right : Side.Left);

    internal void SwapPanels()
    {
        (Left, Right) = (Right, Left);
        ActiveSide = ActiveSide == Side.Left ? Side.Right : Side.Left;
        PanelsSwapped?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    internal Task<CompareTargets> CaptureCompareTargetsAsync(CancellationToken cancellationToken = default)
    {
        var active = ActiveTab;
        var other = ReferenceEquals(active, Left) ? Right : Left;
        return active.CaptureSelection() is { } selection
            ? Engine.ResolveCompareTargetsAsync(selection, other.CaptureSelection(), cancellationToken)
            : Task.FromResult<CompareTargets>(new CompareTargets.None());
    }

    internal async Task<CompareOpening> OpenCompareAsync(ComparisonTool? tool, bool forceBuiltIn, CancellationToken cancellationToken)
    {
        var targets = await CaptureCompareTargetsAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (targets is not CompareTargets.Pair pair)
            return new CompareOpening.ChooseFiles(targets);
        try
        {
            if (tool is null || forceBuiltIn)
            {
                var session = await CompareSession.OpenAsync(pair, cancellationToken: cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    await session.DisposeAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return new CompareOpening.BuiltIn(session);
            }
            await tool.LaunchAsync(pair, cancellationToken);
            return new CompareOpening.External();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            return new CompareOpening.Failed(pair, error);
        }
    }

    /// <summary>
    /// Shows in the panel at <paramref name="side"/> the folder under the active panel's cursor, or the folder that
    /// holds the file under it with the file focused, as Total Commander's Ctrl+Left and Ctrl+Right do. The active
    /// panel stays active.
    /// </summary>
    internal Task ShowInPanelAsync(Side side)
    {
        var source = ActiveTab;
        var target = Tab(side);
        if (!source.HasFolder)
            return Task.CompletedTask;
        if (source.Current is not { } row)
            return ReferenceEquals(source, target) ? Task.CompletedTask : target.NavigateAsync(source.Path);
        if (source.ChildPath(row) is { } folder)
            return target.NavigateAsync(folder);
        return ReferenceEquals(source, target) ? Task.CompletedTask : target.ShowEntryAsync(Path.Join(source.Path, row.Name));
    }

    /// <summary>Marks the differences, as <see cref="MarkDifferencesAsync"/> does, and hides the equal entries in both panels.</summary>
    internal Task HideEqualEntriesAsync() => MarkDifferencesAsync(hideEqual: true);

    internal async Task MarkDifferencesAsync(bool hideEqual = false)
    {
        var left = Left;
        var right = Right;
        if (left.CaptureComparison() is not { } first || right.CaptureComparison() is not { } second)
            return;

        await using var request = new ReadCancellation();
        CancelComparison();
        _comparison = request;
        try
        {
            var marks = await Engine.CompareAsync(first, second, request.Token);
            if (_comparison != request || !left.Matches(first) || !right.Matches(second))
                return;

            left.RequestMarks(marks.Left);
            if (hideEqual)
                left.ShowOnly(marks.Left);
            if (_comparison == request && right.Matches(second))
            {
                right.RequestMarks(marks.Right);
                if (hideEqual)
                    right.ShowOnly(marks.Right);
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (_comparison == request)
                _comparison = null;
        }
    }

    internal void CancelComparison()
    {
        var previous = _comparison;
        _comparison = null;
        previous?.Cancel();
    }

    internal void ToggleHiddenFiles()
    {
        ShowHiddenFiles = !ShowHiddenFiles;
        Left.PublishVisibility();
        Right.PublishVisibility();
        PropertyChanged?.Invoke(this, new(nameof(ShowHiddenFiles)));
    }

    internal void ToggleFavorite(string path)
    {
        var index = Favorites.IndexOf(path);
        if (index >= 0)
            Favorites = Favorites.RemoveAt(index);
        else if (Favorites.Length < ViewState.FavoriteLimit)
            Favorites = Favorites.Add(path);
    }
}
