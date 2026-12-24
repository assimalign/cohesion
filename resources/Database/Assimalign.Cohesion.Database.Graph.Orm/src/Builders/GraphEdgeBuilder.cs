using System;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Names the edge type.
/// </summary>
[DebuggerDisplay("GraphEdgeBuilder")]
[DebuggerTypeProxy(typeof(GraphEdgeBuilder.DebugView))]
public sealed class GraphEdgeBuilder
{
    private readonly Action<string, Type?> _setName;

    internal GraphEdgeBuilder(IOrmEntityNavigation navigation, Action<string, Type?> setName)
    {
        Navigation = navigation;
        _setName = setName;
    }

    internal IOrmEntityNavigation Navigation { get; }

    /// <summary>
    /// Sets the edge type.
    /// </summary>
    /// <param name="name">The name to use in the database.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public GraphEdgeBuilder ToEdge(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _setName(name, null);
        return this;
    }

    private sealed class DebugView
    {
        public DebugView(GraphEdgeBuilder builder)
        {
            _ = builder;
        }
    }
}
