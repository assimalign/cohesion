using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes an entity class and the node or the edge that stores it.
/// </summary>
public sealed class GraphOrmEntityType : IOrmEntityType
{
    internal GraphOrmEntityType(GraphOrmModel model, IOrmEntityType declaration)
    {
        Model = model;
        Declaration = declaration;
    }

    /// <inheritdoc />
    public Type Type => Declaration.Type;

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmType.Model" />
    public GraphOrmModel Model { get; }

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Members => Declaration.Members;

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Values => Declaration.Values;

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Key { get; internal set; } = [];

    /// <inheritdoc />
    public IOrmTypeMember? Version => Declaration.Version;

    /// <inheritdoc cref="IOrmEntityType.Navigations" />
    public IReadOnlyList<GraphOrmNavigation> Navigations { get; internal set; } = [];

    /// <summary>
    /// Gets the node, or <see langword="null"/> when the entity is an edge.
    /// </summary>
    public GraphOrmNode? Node { get; internal set; }

    /// <summary>
    /// Gets the edge, or <see langword="null"/> when the entity is a node.
    /// </summary>
    public GraphOrmEdge? Edge { get; internal set; }

    IOrmModel IOrmType.Model => Model;

    // A graph stores no class together with its base class.
    IOrmEntityType? IOrmEntityType.BaseType => null;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntityType.Navigations => Navigations;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntityType Declaration { get; }

    /// <inheritdoc />
    public override string ToString() => Name;
}
