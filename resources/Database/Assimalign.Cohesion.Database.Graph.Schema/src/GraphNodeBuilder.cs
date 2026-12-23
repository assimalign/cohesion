using System;
using System.Diagnostics;
using System.Linq.Expressions;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// Declares properties and indexes for one node label. Index selectors also declare properties.
/// </summary>
/// <typeparam name="T">The type whose fields and properties the selectors name.</typeparam>
[DebuggerDisplay("GraphNodeBuilder")]
[DebuggerTypeProxy(typeof(GraphNodeBuilder<>.DebugView))]
public sealed class GraphNodeBuilder<T>
{
    private readonly ElementBuilder _element;

    internal GraphNodeBuilder(ElementBuilder element) => _element = element;

    /// <summary>
    /// Declares the selected member under its C# name. Non-nullable value types are required.
    /// </summary>
    /// <param name="selector">A field or property directly on the parameter.</param>
    /// <exception cref="ArgumentNullException">The selector is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select a direct member.</exception>
    public void Property(Expression<Func<T, object?>> selector)
        => _element.Property(selector, required: false);

    /// <summary>
    /// Declares the member as NOT NULL, even if another call already declared it.
    /// </summary>
    /// <param name="selector">A field or property directly on the parameter.</param>
    /// <exception cref="ArgumentNullException">The selector is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select a direct member.</exception>
    public void Required(Expression<Func<T, object?>> selector)
        => _element.Property(selector, required: true);

    /// <summary>
    /// Declares an exact index named <c>Label_Property</c>.
    /// </summary>
    /// <param name="selector">A field or property directly on the parameter.</param>
    /// <exception cref="ArgumentNullException">The selector is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select a direct member.</exception>
    public void Index(Expression<Func<T, object?>> selector)
        => _element.Index(selector, GqlIndexMethod.Exact);

    /// <summary>
    /// Declares a text index named <c>Label_Property_Text</c>.
    /// </summary>
    /// <param name="selector">A field or property directly on the parameter.</param>
    /// <exception cref="ArgumentNullException">The selector is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select a direct member.</exception>
    public void TextIndex(Expression<Func<T, string?>> selector)
        => _element.Index(selector, GqlIndexMethod.Text);

    /// <summary>
    /// Declares a full-text index with the simple analyzer. Search for it by the name
    /// <c>Label_First_Second_FullText</c>, using all selected properties in order.
    /// </summary>
    /// <param name="selectors">The string members in index order.</param>
    /// <exception cref="ArgumentNullException">The selector array or a selector is null.</exception>
    /// <exception cref="ArgumentException">The list is empty, a member is repeated or a selector is indirect.</exception>
    public void FullTextIndex(params Expression<Func<T, string?>>[] selectors)
        => _element.FullTextIndex(ElementBuilder.DefaultAnalyzer, selectors);

    /// <summary>
    /// Declares a full-text index with the given analyzer. Search for it by the name
    /// <c>Label_First_Second_FullText</c>, using all selected properties in order.
    /// </summary>
    /// <param name="analyzer">The analyzer name the engine will resolve.</param>
    /// <param name="selectors">The string members in index order.</param>
    /// <exception cref="ArgumentNullException">The analyzer, selector array or a selector is null.</exception>
    /// <exception cref="ArgumentException">The analyzer is blank, the list is empty, a member is repeated or a selector is indirect.</exception>
    public void FullTextIndex(string analyzer, params Expression<Func<T, string?>>[] selectors)
        => _element.FullTextIndex(analyzer, selectors);

    /// <summary>
    /// Declares a point index named <c>Label_Property_Point</c> without an explicit extent.
    /// </summary>
    /// <param name="selector">A field or property directly on the parameter.</param>
    /// <exception cref="ArgumentNullException">The selector is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select a direct member.</exception>
    public void PointIndex(Expression<Func<T, GraphPoint?>> selector)
        => _element.Index(selector, GqlIndexMethod.Point);

    /// <summary>
    /// Declares a vector index. Search for it by the name <c>Label_Property_Vector</c>.
    /// </summary>
    /// <param name="selector">A field or property directly on the parameter.</param>
    /// <param name="dimension">The number of components in each vector.</param>
    /// <param name="similarity">The measure used to compare vectors.</param>
    /// <exception cref="ArgumentNullException">The selector is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select a direct member.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The dimension is below one or the similarity is undefined.</exception>
    public void VectorIndex(Expression<Func<T, DatabaseVector?>> selector, int dimension,
        GraphVectorSimilarity similarity = GraphVectorSimilarity.Cosine)
        => _element.VectorIndex(selector, dimension, similarity);

    private sealed class DebugView
    {
        public DebugView(GraphNodeBuilder<T> value) { }
    }
}
