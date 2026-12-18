namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// Identifies the index method selected by an OQL index creation statement.
/// </summary>
public enum OqlIndexMethod
{
    /// <summary>The default B-tree for scalar paths and DISTINCT ARRAY keys.</summary>
    BTree,

    /// <summary>A full-text index declared with <c>USING FTS</c>.</summary>
    FullText,

    /// <summary>A vector index declared with <c>CREATE VECTOR INDEX</c>.</summary>
    Vector,

    /// <summary>A planar point index declared with <c>USING PLANAR</c>.</summary>
    Planar,

    /// <summary>A spherical GeoJSON index declared with <c>USING GEO</c>.</summary>
    Geo,
}
