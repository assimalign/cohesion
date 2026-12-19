using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>A node in the executable GQL expression tree.</summary>
public abstract class GqlExpression : QueryExpression
{
    /// <summary>
    /// Initializes a GQL expression with an optional source span.
    /// </summary>
    /// <param name="location">The source span with an exclusive end offset, or null when unavailable.</param>
    protected GqlExpression(Location? location = null) : base(null, location) { }

    internal void SetStatementText(string text) => SetText(text);
}
