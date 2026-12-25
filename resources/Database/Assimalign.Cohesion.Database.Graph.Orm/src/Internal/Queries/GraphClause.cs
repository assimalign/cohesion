using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Is one clause of a query, with the conditions on what it finds.
/// </summary>
internal sealed class GraphClause
{
    /// <summary>
    /// Initializes a clause.
    /// </summary>
    /// <param name="write">Writes the text without the conditions, once the whole query is known.</param>
    /// <param name="names">The names that the next clauses have because of this one.</param>
    public GraphClause(Func<string> write, params IEnumerable<string> names)
    {
        Write = write;
        Names = [.. names];
    }

    public GraphClause(string text, params IEnumerable<string> names)
        : this(() => text, names)
    {
    }

    public Func<string> Write { get; }

    public List<string> Names { get; }

    public List<string> Conditions { get; } = [];

    /// <summary>
    /// Gets whether the conditions are a part of the pattern, so that the database can use an index for them.
    /// </summary>
    public bool IsMatch { get; init; }

    /// <summary>
    /// Gets how the clause finds a related entity, when it only does that.
    /// </summary>
    public GraphHop? Reference { get; init; }

    public override string ToString()
        => Conditions.Count == 0 ? Write() : $"{Write()} {(IsMatch ? "WHERE" : "FILTER")} {string.Join(" AND ", Conditions)}";
}
