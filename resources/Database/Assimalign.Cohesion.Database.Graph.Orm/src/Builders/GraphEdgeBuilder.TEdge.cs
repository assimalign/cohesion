using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Declares an edge that carries data between two nodes.
/// </summary>
/// <typeparam name="TEdge">The edge class.</typeparam>
[DebuggerDisplay("GraphEdgeBuilder")]
[DebuggerTypeProxy(typeof(GraphEdgeBuilder<>.DebugView))]
public sealed class GraphEdgeBuilder<TEdge>
    where TEdge : class, IOrmEntity<TEdge>
{
    private readonly OrmEntityBuilder<TEdge, GraphEdgeBuilder> _edge;
    private GraphEdgeBuilder? _from;
    private GraphEdgeBuilder? _to;

    internal GraphEdgeBuilder(GraphModelBuilder model)
    {
        _edge = new OrmEntityBuilder<TEdge, GraphEdgeBuilder>(model, name: null, (navigation, setName) => new GraphEdgeBuilder(navigation, setName));
    }

    /// <summary>
    /// Declares the node that the edge starts at.
    /// </summary>
    /// <typeparam name="TSource">The node class at this end.</typeparam>
    /// <param name="end">The property of the edge class that leads to the node.</param>
    /// <param name="navigation">The property of the node that leads to its edges, or nothing when it has none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="end"/> is null.</exception>
    /// <exception cref="ArgumentException">A selector does not lead to a writable relationship property of the declared target type.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public void From<TSource>(Expression<Func<TEdge, TSource?>> end, Expression<Func<TSource, IEnumerable<TEdge>?>>? navigation = null)
        where TSource : class, IOrmEntity<TSource>
    {
        ArgumentNullException.ThrowIfNull(end);
        _from = _edge.HasOne(end).WithMany(navigation);
    }

    /// <summary>
    /// Declares the node that the edge leads to.
    /// </summary>
    /// <typeparam name="TTarget">The node class at this end.</typeparam>
    /// <param name="end">The property of the edge class that leads to the node.</param>
    /// <param name="navigation">The property of the node that leads to its edges, or nothing when it has none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="end"/> is null.</exception>
    /// <exception cref="ArgumentException">A selector does not lead to a writable relationship property of the declared target type.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public void To<TTarget>(Expression<Func<TEdge, TTarget?>> end, Expression<Func<TTarget, IEnumerable<TEdge>?>>? navigation = null)
        where TTarget : class, IOrmEntity<TTarget>
    {
        ArgumentNullException.ThrowIfNull(end);
        _to = _edge.HasOne(end).WithMany(navigation);
    }

    /// <summary>
    /// Declares the key. Without it the key is <c>Id</c>, then the entity name followed by <c>Id</c>,
    /// ignoring case, then both ends in order from source to target.
    /// </summary>
    /// <param name="key">The ordered properties or references that identify the edge.</param>
    /// <exception cref="ArgumentNullException">The array or a selector is null.</exception>
    /// <exception cref="ArgumentException">No property is selected or a selector is invalid.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public void HasKey(params Expression<Func<TEdge, object?>>[] key) => _edge.HasKey(key);

    /// <summary>
    /// Selects the value on the edge that counts its changes, as <c>HasVersion</c> of a node does. A save then fails with
    /// <see cref="OrmErrorCode.Outdated"/> instead of overwriting a change that another save made in the meantime.
    /// </summary>
    /// <param name="version">
    /// A property with a setter that is stored as <see cref="int"/> or <see cref="long"/> and cannot be null.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="version"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select such a value.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public void HasVersion(Expression<Func<TEdge, object?>> version) => _edge.HasVersion(version);

    /// <summary>
    /// Selects one value on the edge, to name it.
    /// </summary>
    /// <param name="member">The property holding a stored value.</param>
    /// <returns>The builder for naming the value.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="member"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not name one stored value.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public OrmMemberBuilder Member(Expression<Func<TEdge, object?>> member) => _edge.Member(member);

    internal (GraphEdgeBuilder From, GraphEdgeBuilder To) GetEnds() => (_from ?? throw Refuse(nameof(From)), _to ?? throw Refuse(nameof(To)));

    private static InvalidOperationException Refuse(string end)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EdgeEndMissing, typeof(TEdge).Name, end));

    private sealed class DebugView
    {
        public DebugView(GraphEdgeBuilder<TEdge> builder)
        {
            _ = builder;
        }
    }
}
