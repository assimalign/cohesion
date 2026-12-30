using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes an entity class and the node or the edge that stores it.
/// </summary>
public sealed class GraphOrmEntity : IOrmEntity
{
    internal GraphOrmEntity(IOrmEntity declaration)
    {
        Declaration = declaration;
    }

    /// <inheritdoc />
    public Type Type => Declaration.Type;

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc />
    public IReadOnlyList<IOrmEntityMember> Values => Declaration.Values;

    /// <inheritdoc />
    public IReadOnlyList<IOrmEntityMember> Key { get; internal set; } = [];

    /// <inheritdoc />
    public IOrmEntityMember? Version => Declaration.Version;

    /// <inheritdoc cref="IOrmEntity.Navigations" />
    public IReadOnlyList<GraphOrmNavigation> Navigations { get; internal set; } = [];

    /// <summary>
    /// Gets the node, or <see langword="null"/> when the entity is an edge.
    /// </summary>
    public GraphOrmNode? Node { get; internal set; }

    /// <summary>
    /// Gets the edge, or <see langword="null"/> when the entity is a node.
    /// </summary>
    public GraphOrmEdge? Edge { get; internal set; }

    // A graph stores no class together with its base class.
    IOrmEntity? IOrmEntity.BaseEntity => null;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntity.Navigations => Navigations;

    IReadOnlyList<IOrmStoreObject> IOrmEntity.StoreObjects => [Node is { } node ? node : Edge!];

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntity Declaration { get; }

    /// <inheritdoc />
    public override string ToString() => Name;
}
