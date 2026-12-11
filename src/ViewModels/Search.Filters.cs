using Syno.Index;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>The filters and start requests: both change the one query that <see cref="RunAsync"/> sends.</summary>
public sealed partial class Search
{
    private SearchFilters _filters = SearchFilters.None;
    private SearchFilters? _settledFilters;

    internal SearchFilters Filters => _filters;

    /// <summary>The filters as the search text that says the same, such as "folder: dm:today"; empty
    /// when no filter is set. The page shows it beside the typed text, so a filter is never hidden.</summary>
    public string FilterText => _filters.Text;

    public bool HasFilters => !_filters.IsClear;

    internal SearchSort Order => _order;

    /// <summary>Searches again with these filters when they differ from the current ones.</summary>
    internal Task SetFiltersAsync(SearchFilters filters)
    {
        if (_isClosed || filters == _filters)
            return Task.CompletedTask;
        _filters = filters;
        RaiseFilters();
        return CatchUpAsync();
    }

    internal Task ClearFiltersAsync() => SetFiltersAsync(SearchFilters.None);

    /// <summary>Takes what a start of pSyCo asks Search for and searches at once, as Enter does. With text,
    /// the other filters start clear, as in gozler-ui; without it, only Location changes. A match option or
    /// an order the request leaves out keeps its value.</summary>
    internal Task TakeRequestAsync(StartAction.Search request)
    {
        if (_isClosed)
            return Task.CompletedTask;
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
        RaiseFilters();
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

    private void RaiseFilters()
    {
        Raise(nameof(Filters));
        Raise(nameof(FilterText));
        Raise(nameof(HasFilters));
    }
}
