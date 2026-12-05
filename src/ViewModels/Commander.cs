using System.Collections.Immutable;
using System.ComponentModel;
using Syno.SynapseCommander.Models;
using Syno.SynapseCommander.Services;

namespace Syno.SynapseCommander.ViewModels;

public sealed class Commander : INotifyPropertyChanged
{
    private ReadCancellation? _comparison;

    public Commander(ViewState state, Engine engine)
    {
        ActiveSide = state.ActiveSide;
        ShowHiddenFiles = state.ShowHiddenFiles;
        Favorites = state.Favorites;
        Left = new(engine, state.LeftFolder ?? string.Empty, state.LeftRecent, () => ShowHiddenFiles);
        Right = new(engine, state.RightFolder ?? string.Empty, state.RightRecent, () => ShowHiddenFiles);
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

    internal async Task MarkDifferencesAsync()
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
            if (_comparison == request && right.Matches(second))
                right.RequestMarks(marks.Right);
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
