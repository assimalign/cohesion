using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// An index creation statement for a B-tree, full-text, vector, planar or geospatial index.
/// B-tree indexes can include one <c>DISTINCT ARRAY</c> key.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlCreateIndexExpression")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Language.OqlCreateIndexExpression.DebugView))]
public sealed class OqlCreateIndexExpression : OqlExpression
{
    /// <summary>Initializes a document index creation statement.</summary>
    /// <param name="indexName">The name of the index to create.</param>
    /// <param name="collection">The collection name; the executor rejects reserved system collections as read-only.</param>
    /// <param name="path">The document path indexed within the collection.</param>
    /// <param name="location">The source span, with an exclusive end offset.</param>
    public OqlCreateIndexExpression(
        string indexName,
        string collection,
        OqlPathExpression path,
        Location? location = null) : this(indexName, collection, [path], false, false, location) { }

    /// <summary>Initializes a composite index creation statement.</summary>
    /// <param name="indexName">The index name.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="paths">The ordered document key paths.</param>
    /// <param name="isUnique">Whether valued scalar keys must be unique.</param>
    /// <param name="ifNotExists">Whether an existing name is a no-op.</param>
    /// <param name="location">The statement span.</param>
    /// <param name="includeMissing">Whether the leading scalar key includes MISSING documents.</param>
    /// <exception cref="ArgumentNullException">The paths are null.</exception>
    public OqlCreateIndexExpression(string indexName, string collection, IReadOnlyList<OqlPathExpression> paths,
        bool isUnique, bool ifNotExists, Location? location = null, bool includeMissing = false)
        : this(indexName, collection, (paths ?? throw new ArgumentNullException(nameof(paths))).Cast<OqlExpression>().ToArray(), isUnique, ifNotExists, location, includeMissing) { }

    /// <summary>Initializes an index with scalar paths and at most one DISTINCT ARRAY comprehension.</summary>
    /// <param name="indexName">The index name.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="keys">Ordered paths or ARRAY comprehensions; every comprehension denotes DISTINCT.</param>
    /// <param name="isUnique">Whether the scalar-only index is unique.</param>
    /// <param name="ifNotExists">Whether an existing name is a no-op.</param>
    /// <param name="location">The statement span.</param>
    /// <param name="includeMissing">Whether the leading scalar key includes MISSING documents.</param>
    /// <exception cref="ArgumentNullException">The keys are null.</exception>
    public OqlCreateIndexExpression(string indexName, string collection, IReadOnlyList<OqlExpression> keys,
        bool isUnique, bool ifNotExists, Location? location = null, bool includeMissing = false) : base(location)
    {
        ArgumentNullException.ThrowIfNull(keys);
        IndexName = indexName;
        Collection = collection;
        Keys = Array.AsReadOnly(keys.ToArray());
        Paths = Keys.All(key => key is OqlPathExpression)
            ? Array.AsReadOnly(Keys.Cast<OqlPathExpression>().ToArray()) : Array.Empty<OqlPathExpression>();
        IncludeMissing = includeMissing;
        IsUnique = isUnique;
        IfNotExists = ifNotExists;
    }

    /// <summary>Gets the name of the index to create.</summary>
    public string IndexName { get; }

    /// <summary>Gets the collection name; database qualification is never accepted.</summary>
    public string Collection { get; }

    /// <summary>Gets the first scalar path. Use Keys for an array index.</summary>
    public OqlPathExpression Path => Paths[0];

    /// <summary>Gets the ordered scalar paths, or an empty list for an array index.</summary>
    public IReadOnlyList<OqlPathExpression> Paths { get; }

    /// <summary>Gets ordered paths and DISTINCT ARRAY comprehensions.</summary>
    public IReadOnlyList<OqlExpression> Keys { get; }

    /// <summary>
    /// Gets the analyzer name for <c>USING FTS</c>, which defaults to <c>simple</c>,
    /// or <see langword="null"/> for other index kinds.
    /// </summary>
    public string? FullTextAnalyzer { get; internal init; }

    /// <summary>
    /// Gets the coordinate count for a vector index, or <see langword="null"/> for other index kinds.
    /// </summary>
    public int? VectorDimension { get; internal init; }

    /// <summary>
    /// Gets the canonical vector metric (default <c>L2_SQUARED</c>), or <see langword="null"/> for other index kinds.
    /// </summary>
    public string? VectorSimilarity { get; internal init; }

    /// <summary>
    /// Gets the index method selected by the statement. Public constructors default to
    /// <see cref="OqlIndexMethod.BTree"/>.
    /// </summary>
    public OqlIndexMethod Method { get; internal init; }

    /// <summary>
    /// Gets the inclusive lower bound on both planar axes, or null for other methods.
    /// </summary>
    public double? PlanarMin { get; internal init; }

    /// <summary>
    /// Gets the exclusive upper bound on both planar axes, or null for other methods.
    /// </summary>
    public double? PlanarMax { get; internal init; }

    /// <summary>
    /// Gets the grid depth per planar axis, or null for other methods.
    /// </summary>
    public int? PlanarBits { get; internal init; }

    /// <summary>Gets whether the leading scalar key includes MISSING documents.</summary>
    public bool IncludeMissing { get; }

    /// <summary>Gets whether valued scalar keys must be unique.</summary>
    public bool IsUnique { get; }

    /// <summary>Gets whether an existing name is a no-op.</summary>
    public bool IfNotExists { get; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.Language.OqlCreateIndexExpression _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Language.OqlCreateIndexExpression value)
        {
            _target = value;
        }

        public string IndexName => _target.IndexName;
        public string Collection => _target.Collection;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Documents.Language.OqlPathExpression> Paths => _target.Paths;
        public IReadOnlyList<OqlExpression> Keys => _target.Keys;
        public string? FullTextAnalyzer => _target.FullTextAnalyzer;
        public OqlIndexMethod Method => _target.Method;
        public double? PlanarMin => _target.PlanarMin;
        public double? PlanarMax => _target.PlanarMax;
        public int? PlanarBits => _target.PlanarBits;
        public int? VectorDimension => _target.VectorDimension;
        public string? VectorSimilarity => _target.VectorSimilarity;
        public bool IncludeMissing => _target.IncludeMissing;
        public bool IsUnique => _target.IsUnique;
        public bool IfNotExists => _target.IfNotExists;
        public string? Text => _target.Text;
        public global::Assimalign.Cohesion.Database.Language.Location? Location => _target.Location;
    }
}
