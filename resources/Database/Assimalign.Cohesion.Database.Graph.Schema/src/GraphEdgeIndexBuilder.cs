using System;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Schema.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// Chooses the kind and properties of a named edge index.
/// </summary>
[DebuggerDisplay("GraphEdgeIndexBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class GraphEdgeIndexBuilder
{
    private readonly IndexBuilder _index;

    internal GraphEdgeIndexBuilder(IndexBuilder index) => _index = index;

    /// <summary>
    /// Declares a full-text index with the simple analyzer.
    /// </summary>
    /// <param name="properties">The declared STRING property names in index order.</param>
    /// <exception cref="ArgumentNullException">The array or a property name is null.</exception>
    /// <exception cref="ArgumentException">The list is empty or a name is blank or repeated.</exception>
    public void FullText(params string[] properties) => _index.FullText("simple", properties);

    /// <summary>
    /// Declares a full-text index with the specified analyzer.
    /// </summary>
    /// <param name="analyzer">The analyzer name the engine will resolve.</param>
    /// <param name="properties">The declared STRING property names in index order.</param>
    /// <exception cref="ArgumentNullException">The analyzer, array or a property name is null.</exception>
    /// <exception cref="ArgumentException">A name is blank, the list is empty or a property is repeated.</exception>
    public void FullText(string analyzer, string[] properties) => _index.FullText(analyzer, properties);

    /// <summary>
    /// Declares a point index with the engine default extent.
    /// </summary>
    /// <param name="property">The name of a declared POINT property.</param>
    /// <exception cref="ArgumentNullException">The property name is null.</exception>
    /// <exception cref="ArgumentException">The property name is empty or white space.</exception>
    public void Point(string property) => _index.Single(GqlIndexMethod.Point, property);

    /// <summary>
    /// Declares a vector index.
    /// </summary>
    /// <param name="property">The name of a declared VECTOR property.</param>
    /// <param name="dimension">The number of components in each indexed vector.</param>
    /// <param name="similarity">The measure used to compare vectors.</param>
    /// <exception cref="ArgumentNullException">The property name is null.</exception>
    /// <exception cref="ArgumentException">The property name is empty or white space.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The dimension is below one or the similarity is undefined.</exception>
    public void Vector(string property, int dimension, GraphVectorSimilarity similarity = GraphVectorSimilarity.Cosine)
        => _index.Vector(property, dimension, similarity);

    private sealed class DebugView
    {
        public DebugView(GraphEdgeIndexBuilder value) { }
    }
}
