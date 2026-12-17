using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>A MATCH or OPTIONAL MATCH with its own graph pattern and filter.</summary>
/// <param name="Paths">The finite paths joined within this clause.</param>
/// <param name="Predicate">The optional filter over variables bound through this clause.</param>
/// <param name="Optional">Whether an unmatched input row keeps its bindings and nulls new variables.</param>
public sealed record GqlMatchClause(IReadOnlyList<GqlPathPattern> Paths, GqlExpression? Predicate, bool Optional)
{
    // A plain MATCH keeps a single reference for its filter.
    private readonly object? _filter = Predicate;

    /// <summary>
    /// Gets the filter evaluated after any search.
    /// </summary>
    public GqlExpression? Predicate
    {
        get => _filter is SearchFilter filter ? filter.Predicate : (GqlExpression?)_filter;
        init => _filter = Search is { } search ? new SearchFilter(search, value) : value;
    }

    /// <summary>
    /// Gets the optional index search on this pattern.
    /// </summary>
    public GqlSearchClause? Search
    {
        get => (_filter as SearchFilter)?.Search;
        init => _filter = value is null ? Predicate : new SearchFilter(value, Predicate);
    }

    private sealed record SearchFilter(GqlSearchClause Search, GqlExpression? Predicate);
}
