using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>A node in the OQL expression tree.</summary>
public abstract class OqlExpression : QueryExpression
{
    /// <summary>
    /// Initializes an OQL expression with an optional source span.
    /// </summary>
    /// <param name="location">The source span with an exclusive end offset, or null when unavailable.</param>
    protected OqlExpression(Location? location = null) : base(null, location) { }

    internal void SetStatementText(string text) => SetText(text);
}
