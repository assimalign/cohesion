using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Identifies the access method of a named Graph index.
/// </summary>
internal enum GraphIndexKind : byte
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
internal enum GraphVectorSimilarity : byte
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
internal enum GraphIndexElementKind : byte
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
internal readonly record struct GraphIndexMetadata
{
    /// <summary>
    /// Describes an exact or trigram index over one node property.
    /// </summary>
    internal GraphIndexMetadata(Guid labelId, string name, string propertyKey, GraphIndexKind kind = GraphIndexKind.Exact)
        : this(name, kind, GraphIndexElementKind.Node, [labelId], [propertyKey], null)
    {
        System.Diagnostics.Debug.Assert(kind is GraphIndexKind.Exact or GraphIndexKind.Text);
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

    internal string Name { get; }
    internal GraphIndexKind Kind { get; }
    internal GraphIndexElementKind ElementKind { get; }
    // A match on any of the owners qualifies. Property order determines the field numbers.
    internal IReadOnlyList<Guid> DefinitionIds { get; }
    internal IReadOnlyList<string> Properties { get; }
    internal string? Analyzer { get; }
    internal GraphPointExtent? Extent { get; }

    internal int? Dimension { get; }
    internal GraphVectorSimilarity? Similarity { get; }

    /// <summary>
    /// Compares the complete ordered definitions.
    /// </summary>
    public bool Equals(GraphIndexMetadata other)
        => Name == other.Name && Kind == other.Kind && ElementKind == other.ElementKind && Analyzer == other.Analyzer &&
            Dimension == other.Dimension && Similarity == other.Similarity && Extent == other.Extent &&
            (DefinitionIds == other.DefinitionIds || DefinitionIds is not null && other.DefinitionIds is not null && DefinitionIds.SequenceEqual(other.DefinitionIds)) &&
            (Properties == other.Properties || Properties is not null && other.Properties is not null && Properties.SequenceEqual(other.Properties));

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Name, Kind, ElementKind, Analyzer, Dimension, Similarity, Extent);
}
