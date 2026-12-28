using System;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Graph.Schema.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// Declares properties and indexes for one relationship type.
/// </summary>
[DebuggerDisplay("GraphEdgeBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class GraphEdgeBuilder
{
    private readonly ElementBuilder _element;

    internal GraphEdgeBuilder(ElementBuilder element) => _element = element;

    /// <summary>
    /// Declares a nullable property. Choose its type once.
    /// </summary>
    /// <param name="name">The property name, unique on this relationship type.</param>
    /// <returns>The property builder.</returns>
    /// <exception cref="ArgumentNullException">The name is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    public GraphPropertyBuilder Property(string name) => _element.Property(name);

    /// <summary>
    /// Declares an index on properties of this relationship type. Choose its kind once.
    /// </summary>
    /// <param name="name">The index name, unique across the graph type.</param>
    /// <returns>The index builder.</returns>
    /// <exception cref="ArgumentNullException">The name is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    public GraphEdgeIndexBuilder Index(string name) => new(_element.Index(name));

    private sealed class DebugView
    {
        public DebugView(GraphEdgeBuilder value) { }
    }
}
