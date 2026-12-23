using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Describes a tree, full-text, vector, planar or geospatial index with ordered, case-sensitive
/// document key paths.
/// </summary>
internal readonly record struct DocumentIndexMetadata
{
    // Both spatial methods share this one reference. A null reference denotes a nonspatial index.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly DocumentSpatialIndexOptions? _spatialOptions;

    /// <summary>
    /// Snapshots 1 to 32 ordered keys. A DISTINCT array key can occur only once and
    /// precludes UNIQUE. A leading array key also precludes INCLUDE MISSING (CD03025).
    /// </summary>
    public DocumentIndexMetadata(Guid collectionId, string name, IReadOnlyList<DocumentIndexKey> keys,
        bool isUnique, bool includeMissing, ulong objectId)
    {
        ArgumentNullException.ThrowIfNull(keys);
        keys = Array.AsReadOnly(keys.ToArray());
        ArgumentOutOfRangeException.ThrowIfLessThan(keys.Count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keys.Count, 32);
        foreach (var key in keys) { ArgumentNullException.ThrowIfNull(key); }
        int arrays = keys.Count(key => key.ArraySource is not null);
        if (arrays > 1 || arrays != 0 && isUnique || includeMissing && keys[0].ArraySource is not null)
        { throw new DocumentCatalogException("CD03025", ErrorMessages.ArrayIndexDefinitionInvalid); }
        CollectionId = collectionId;
        Name = name;
        Keys = keys;
        // The scalar-only planner must not infer complete document coverage from a
        // scalar prefix of an array index (empty/filtered arrays have no postings).
        Paths = arrays == 0 ? Array.AsReadOnly(keys.Select(key => key.Path).ToArray()) : Array.Empty<string>();
        IsUnique = isUnique;
        IncludeMissing = includeMissing;
        ObjectId = objectId;
    }

    // These on-disk codes identify simple v1 and english v1 with accents preserved.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal byte AnalyzerId { get; init; }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal ushort Dimension { get; init; }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal DocumentSimilarity Similarity { get; init; }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal DocumentPlanarOptions? Planar
    {
        get => _spatialOptions?.Planar;
        init => _spatialOptions = value is null ? null : new(value);
    }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal DocumentSpatialIndexOptions? Spatial
    {
        get => _spatialOptions;
        init => _spatialOptions = value;
    }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal bool IsGeo => _spatialOptions is { Planar: null };

    // Physical generations are positive Int64 transaction sequences. The high
    // half is disjoint, with the high bit alone reserved for content pages.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal ulong NullOwner => ObjectId | (1UL << 63);

    public Guid CollectionId { get; }
    public string Name { get; }
    /// <summary>
    /// The leading scalar path is empty for an array index or a default definition.
    /// </summary>
    public string Path => Paths is not { Count: > 0 } ? string.Empty : Paths[0];
    /// <summary>
    /// Scalar paths are empty for an array index. Use <see cref="Keys"/> to inspect mixed keys.
    /// </summary>
    public IReadOnlyList<string> Paths { get; }
    public IReadOnlyList<DocumentIndexKey> Keys { get; }
    /// <summary>
    /// Uniqueness applies to valued scalar keys.
    /// </summary>
    public bool IsUnique { get; }
    /// <summary>
    /// A leading array key cannot include MISSING documents.
    /// </summary>
    public bool IncludeMissing { get; }
    /// <summary>
    /// The physical owner distinguishes successive builds of the same named index.
    /// </summary>
    public ulong ObjectId { get; }

    /// <summary>
    /// Compares index definitions, including analyzer, vector and spatial options and the values of their
    /// ordered keys.
    /// </summary>
    public bool Equals(DocumentIndexMetadata other) => CollectionId == other.CollectionId && Name == other.Name &&
        ObjectId == other.ObjectId && _spatialOptions == other._spatialOptions && Dimension == other.Dimension && Similarity == other.Similarity &&
        AnalyzerId == other.AnalyzerId && IsUnique == other.IsUnique && IncludeMissing == other.IncludeMissing &&
        (ReferenceEquals(Keys, other.Keys) || Keys is not null && other.Keys is not null && Keys.SequenceEqual(other.Keys));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(CollectionId); hash.Add(Name); hash.Add(ObjectId); hash.Add(IsUnique); hash.Add(IncludeMissing); hash.Add(AnalyzerId);
        if (_spatialOptions is not null) { hash.Add(_spatialOptions); }
        if (Dimension != 0) { hash.Add(Dimension); hash.Add(Similarity); }
        if (Keys is not null) { foreach (var key in Keys) { hash.Add(key); } }
        return hash.ToHashCode();
    }
}
