using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The filters and start requests: both change the one query that <see cref="RunAsync"/> sends. The filter pane's
/// state is kept as gozler-ui keeps it: whether the pane shows, the person's choices and the latest chosen folders.
/// </summary>
public sealed partial class Search
{
    private SearchFilters _filters = SearchFilters.None;
    private SearchFilters? _settledFilters;
    // The choices to keep across restarts. They differ from _filters only after a start request set filters that the
    // person did not choose.
    private SearchFilters _savedFilters = SearchFilters.None;
    private ImmutableArray<string> _latestFolders = [];
    private bool _isFilterPaneOpen;
    private readonly IndexHealth? _index;
    private bool _isFollowingVolumes;
    private IReadOnlyList<SearchLocation> _volumes = [];

    internal SearchFilters Filters => _filters;

    /// <summary>The filters as the search text that says the same, such as "folder: dm:today"; empty
    /// when no filter is set. The page shows it beside the typed text, so a filter is never hidden.</summary>
    public string FilterText => _filters.Text;

    public bool HasFilters => !_filters.IsClear;

    internal SearchSort Order => _order;

    internal bool IsFilterPaneOpen => _isFilterPaneOpen;

    /// <summary>The filter pane as it is kept across restarts.</summary>
    internal SearchFilterPane SavedFilterPane => new()
    {
        IsOpen = _isFilterPaneOpen,
        Filters = _savedFilters,
        LatestFolders = _latestFolders
    };

    /// <summary>
    /// The Location list, as gozler-ui's: Everywhere, each indexed volume by its mount, then the latest chosen
    /// folders. A Location that is none of them, such as a start request's folder, is an item of its own, so the list
    /// always shows the Location that is set.
    /// </summary>
    internal IReadOnlyList<SearchLocation> Locations
    {
        get
        {
            List<SearchLocation> items = [new(null), .. _volumes];
            foreach (var folder in _latestFolders)
                Add(folder);
            if (_filters.Location is { } location)
                Add(location);
            return items;

            void Add(string folder)
            {
                if (!items.Any(item => string.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase)))
                    items.Add(new(folder));
            }
        }
    }

    /// <summary>Shows or hides the filter pane. Shown, its Location list follows the index's volumes.</summary>
    internal void ShowFilterPane(bool open)
    {
        if (_isClosed || open == _isFilterPaneOpen)
            return;
        _isFilterPaneOpen = open;
        Raise(nameof(IsFilterPaneOpen));
        FollowVolumes();
    }

    /// <summary>Searches again with these filters when they differ from the current ones. Without a Location,
    /// Only directly in this folder is off, as in gozler-ui.</summary>
    internal Task SetFiltersAsync(SearchFilters filters)
    {
        if (filters.Location is null)
            filters = filters with { DirectChildren = false };
        if (_isClosed || filters == _filters)
            return Task.CompletedTask;
        _savedFilters = filters.SavedOver(_filters, _savedFilters);
        var movedLocation = filters.Location != _filters.Location;
        _filters = filters;
        RaiseFilters(movedLocation);
        return CatchUpAsync();
    }

    /// <summary>Every group at its first choice; the latest chosen folders stay in the Location list.</summary>
    internal Task ClearFiltersAsync() => SetFiltersAsync(SearchFilters.None);

    /// <summary>Searches in <paramref name="folder"/>, which joins the latest chosen folders unless it is one of them
    /// already. Past <see cref="SearchFilterPane.LatestFolderLimit"/>, the oldest leaves.</summary>
    internal Task ChooseFolderAsync(string folder)
    {
        if (_isClosed)
            return Task.CompletedTask;
        if (!_latestFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            var latest = _latestFolders.Add(folder);
            _latestFolders = latest.RemoveRange(0, Math.Max(0, latest.Length - SearchFilterPane.LatestFolderLimit));
            Raise(nameof(Locations));
        }
        return SetFiltersAsync(_filters with { Location = folder });
    }

    /// <summary>Takes what a start of pSyCo asks Search for and searches at once, as Enter does. With text,
    /// the other filters start clear, as in gozler-ui; without it, only Location changes. A match option or
    /// an order the request leaves out keeps its value. The request's filters are not kept across restarts.</summary>
    internal Task TakeRequestAsync(StartAction.Search request)
    {
        if (_isClosed)
            return Task.CompletedTask;
        var movedLocation = request.Location != _filters.Location;
        _filters = request.Text is null
            ? _filters with { Location = request.Location, DirectChildren = false }
            : SearchFilters.None with { Location = request.Location };
        _options = _options with
        {
            Match = request.Match ?? _options.Match,
            MatchCase = request.MatchCase ?? _options.MatchCase,
            MatchPath = request.MatchPath ?? _options.MatchPath
        };
        _order = new SearchSort(request.SortKey ?? _order.Key, request.Descending ?? _order.Descending);
        if (request.Text is { } text)
            _text = text;
        RaiseFilters(movedLocation);
        Raise(nameof(MatchCase));
        Raise(nameof(MatchPath));
        Raise(nameof(Match));
        Raise(nameof(Order));
        return CatchUpAsync();
    }

    /// <summary>The typed text's query with the filters' clauses and scope added. The plain typed query
    /// when no filter is set.</summary>
    /// <exception cref="QuerySyntaxException">The typed text does not parse, or a filter does not, as a
    /// custom date range that begins after it ends; a filter's error has no column.</exception>
    private static SearchQuery Compose(string text, QueryOptions options, SearchFilters filters)
    {
        if (filters.IsClear)
            return SearchQuery.Parse(text, options);
        SearchQuery filter;
        try
        {
            filter = SearchQuery.Parse(filters.Clauses,
                new QueryOptions(Scope: filters.Location, DirectChildren: filters.IsDirectChildren));
        }
        catch (QuerySyntaxException error)
        {
            throw new QuerySyntaxException(error.Message, column: 0);
        }
        return SearchQuery.Parse(text, options).And(filter);
    }

    private void RaiseFilters(bool movedLocation)
    {
        Raise(nameof(Filters));
        Raise(nameof(FilterText));
        Raise(nameof(HasFilters));
        if (movedLocation)
            Raise(nameof(Locations));
    }

    /// <summary>
    /// While the page and the pane show, the Location list follows the volumes the index holds, as the index's state
    /// publishes them: a drive that appears or goes, or whose index changes its state, changes its item. The state's
    /// owner reads it, so this adds no read of its own.
    /// </summary>
    private void FollowVolumes()
    {
        if (_index is not { } index)
            return;
        var follows = !_isClosed && _isShown && _isFilterPaneOpen;
        if (follows == _isFollowingVolumes)
            return;
        _isFollowingVolumes = follows;
        if (follows)
        {
            index.PropertyChanged += OnIndexChanged;
            ShowVolumes(index.Status);
        }
        else
            index.PropertyChanged -= OnIndexChanged;
        index.SetViewing(IndexViewer.SearchLocations, follows);
    }

    private void OnIndexChanged(object? sender, PropertyChangedEventArgs args) => ShowVolumes(_index!.Status);

    /// <summary>A state the service did not give keeps the volumes shown before, so the list never loses a drive it
    /// could show.</summary>
    private void ShowVolumes(IndexStatus? status)
    {
        if (status is null)
            return;
        IReadOnlyList<SearchLocation> volumes =
            [.. status.Volumes.Where(volume => volume.Mounts.Count > 0).Select(volume => new SearchLocation(volume.Mounts[0], IndexHealth.StateOf(volume.Phase)))];
        if (volumes.SequenceEqual(_volumes))
            return;
        _volumes = volumes;
        Raise(nameof(Locations));
    }
}
