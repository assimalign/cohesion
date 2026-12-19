namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// Identifies the index method requested by a schema command.
/// </summary>
public enum GqlIndexMethod
{
    /// <summary>
    /// An exact property index declared with <c>CREATE INDEX</c>.
    /// </summary>
    Exact,

    /// <summary>
    /// A case-sensitive trigram index declared with <c>CREATE TEXT INDEX</c>.
    /// </summary>
    Text,

    /// <summary>
    /// An analyzed full-text index declared with <c>CREATE FULLTEXT INDEX</c>.
    /// </summary>
    FullText,

    /// <summary>
    /// A nearest-neighbor index declared with <c>CREATE VECTOR INDEX</c>.
    /// </summary>
    Vector,

    /// <summary>
    /// A spatial index declared with <c>CREATE POINT INDEX</c>.
    /// </summary>
    Point
}
