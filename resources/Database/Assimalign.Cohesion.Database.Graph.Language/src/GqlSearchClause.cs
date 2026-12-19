namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// Identifies the search index family named by a SEARCH clause.
/// </summary>
public enum GqlSearchIndexKind
{
    /// <summary>
    /// A full-text posting index.
    /// </summary>
    FullText,
    /// <summary>
    /// A vector index.
    /// </summary>
    Vector
}

/// <summary>
/// Constrains a MATCH binding to the ranked results of an index query.
/// </summary>
/// <param name="Variable">The element variable in the enclosing pattern.</param>
/// <param name="Kind">The requested search family.</param>
/// <param name="Index">The literal index name.</param>
/// <param name="Query">The expression over incoming bindings.</param>
/// <param name="Limit">The optional result count before the enclosing filter.</param>
/// <param name="Score">The optional score binding.</param>
public sealed record GqlSearchClause(string Variable, GqlSearchIndexKind Kind, string Index,
    GqlExpression Query, GqlExpression? Limit = null, string? Score = null)
{
    /// <summary>
    /// Gets the optional vector search predicate evaluated before the inner limit.
    /// </summary>
    public GqlExpression? Predicate { get; init; }
}
