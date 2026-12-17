using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph.Catalog;

/// <summary>
/// Identifies the access method of a named Graph index.
/// </summary>
public enum GraphIndexKind : byte
{
    /// <summary>
    /// An exact scalar index.
    /// </summary>
    Exact,
    /// <summary>
    /// A case-sensitive trigram index.
    /// </summary>
    Text,
    /// <summary>
    /// An analyzed, ranked posting index.
    /// </summary>
    FullText,
    /// <summary>
    /// A nearest-neighbor vector index.
    /// </summary>
    Vector,
    /// <summary>
    /// A spatial cell index over point values.
    /// </summary>
    Point
}

/// <summary>
/// Identifies the similarity used to rank vector index results.
/// </summary>
public enum GraphVectorSimilarity : byte
{
    /// <summary>
    /// Cosine similarity rescaled to the unit interval.
    /// </summary>
    Cosine = 1,
    /// <summary>
    /// The reciprocal of one plus squared Euclidean distance.
    /// </summary>
    Euclidean = 2
}

/// <summary>
/// Identifies the elements an index covers.
/// </summary>
public enum GraphIndexElementKind : byte
{
    /// <summary>
    /// Nodes selected by label.
    /// </summary>
    Node,
    /// <summary>
    /// Relationships selected by type.
    /// </summary>
    Relationship
}

/// <summary>
/// A named, nonunique index with stable catalog identities in declaration order.
/// </summary>
public readonly record struct GraphIndexMetadata
{
    /// <summary>
    /// Describes an exact or trigram index over one node property.
    /// </summary>
    /// <param name="labelId">The label identity.</param>
    /// <param name="name">The database-wide rule name.</param>
    /// <param name="propertyKey">The indexed key.</param>
    /// <param name="kind">The scalar or trigram access method.</param>
    /// <exception cref="ArgumentOutOfRangeException">The kind is neither Exact nor Text.</exception>
    public GraphIndexMetadata(Guid labelId, string name, string propertyKey, GraphIndexKind kind = GraphIndexKind.Exact)
        : this(name, kind, GraphIndexElementKind.Node, [labelId], [propertyKey], null)
    {
        if (kind is not (GraphIndexKind.Exact or GraphIndexKind.Text)) { throw new ArgumentOutOfRangeException(nameof(kind)); }
    }

    internal GraphIndexMetadata(string name, GraphIndexKind kind, GraphIndexElementKind elementKind,
        Guid[] definitionIds, string[] properties, string? analyzer,
        int? dimension = null, GraphVectorSimilarity? similarity = null, GraphPointExtent? extent = null)
    {
        Name = name;
        Kind = kind;
        ElementKind = elementKind;
        DefinitionIds = Array.AsReadOnly(definitionIds);
        Properties = Array.AsReadOnly(properties);
        Analyzer = analyzer;
        Extent = extent;
        Dimension = dimension;
        Similarity = similarity;
    }

    /// <summary>
    /// Gets the ordinal schema-rule name.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the access method.
    /// </summary>
    public GraphIndexKind Kind { get; }
    /// <summary>
    /// Gets the indexed element kind.
    /// </summary>
    public GraphIndexElementKind ElementKind { get; }
    /// <summary>
    /// Gets the stable label or relationship type identities, any of which qualifies an element.
    /// </summary>
    public IReadOnlyList<Guid> DefinitionIds { get; }
    /// <summary>
    /// Gets the indexed keys in field order.
    /// </summary>
    public IReadOnlyList<string> Properties { get; }
    /// <summary>
    /// Gets the full-text analyzer name, or null for other kinds.
    /// </summary>
    public string? Analyzer { get; }
    internal GraphPointExtent? Extent { get; }

    /// <summary>
    /// Gets the vector dimension, or null for other kinds.
    /// </summary>
    public int? Dimension { get; }
    /// <summary>
    /// Gets the vector similarity, or null for other kinds.
    /// </summary>
    public GraphVectorSimilarity? Similarity { get; }

    /// <summary>
    /// Compares the complete ordered definitions.
    /// </summary>
    /// <param name="other">The definition to compare.</param>
    /// <returns>Whether all fields and members agree.</returns>
    public bool Equals(GraphIndexMetadata other)
        => Name == other.Name && Kind == other.Kind && ElementKind == other.ElementKind && Analyzer == other.Analyzer &&
            Dimension == other.Dimension && Similarity == other.Similarity && Extent == other.Extent &&
            (DefinitionIds == other.DefinitionIds || DefinitionIds is not null && other.DefinitionIds is not null && DefinitionIds.SequenceEqual(other.DefinitionIds)) &&
            (Properties == other.Properties || Properties is not null && other.Properties is not null && Properties.SequenceEqual(other.Properties));

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Name, Kind, ElementKind, Analyzer, Dimension, Similarity, Extent);
}
