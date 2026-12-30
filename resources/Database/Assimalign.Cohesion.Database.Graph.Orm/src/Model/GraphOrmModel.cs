using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes how nodes and edges store the entities of a context.
/// </summary>
public sealed class GraphOrmModel : IOrmModel
{
    internal GraphOrmModel(IOrmModel declaration)
    {
        var entities = declaration.Entities.ToDictionary(entity => entity, entity => new GraphOrmEntityType(this, entity));
        var navigations = declaration.Relationships.SelectMany(relationship => new[] { relationship, relationship.Inverse })
            .ToDictionary(navigation => navigation, navigation => new GraphOrmNavigation(navigation, entities[navigation.Source], entities[navigation.Target]));
        foreach (var (declared, entity) in entities)
        {
            entity.Key = [.. declared.Key.Select(part => part is IOrmEntityNavigation reference ? navigations[reference] : part)];
            entity.Navigations = [.. declared.Navigations.Select(navigation => navigations[navigation])];
        }

        foreach (var (declared, navigation) in navigations)
        {
            navigation.Inverse = navigations[declared.Inverse];
        }

        Types = [.. declaration.Types.Select(type => type is IOrmEntityType entity ? entities[entity] : type)];
        Entities = [.. declaration.Entities.Select(entity => entities[entity])];
        Relationships = [.. declaration.Relationships.Select(relationship => navigations[relationship])];
    }

    /// <inheritdoc />
    public IReadOnlyList<IOrmType> Types { get; }

    /// <inheritdoc cref="IOrmModel.Entities" />
    public IReadOnlyList<GraphOrmEntityType> Entities { get; }

    /// <inheritdoc cref="IOrmModel.Relationships" />
    public IReadOnlyList<GraphOrmNavigation> Relationships { get; }

    /// <summary>
    /// Gets the nodes, one for each entity that is not an edge.
    /// </summary>
    public IReadOnlyList<GraphOrmNode> Nodes { get; internal set; } = [];

    /// <summary>
    /// Gets the edges, one for each relationship between two nodes and one for each edge class.
    /// </summary>
    public IReadOnlyList<GraphOrmEdge> Edges { get; internal set; } = [];

    IReadOnlyList<IOrmEntityType> IOrmModel.Entities => Entities;

    IReadOnlyList<IOrmEntityNavigation> IOrmModel.Relationships => Relationships;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IReadOnlyDictionary<Type, EntityMap> Maps { get; set; } = ReadOnlyDictionary<Type, EntityMap>.Empty;

    /// <summary>
    /// Writes each node and each edge on a line.
    /// </summary>
    /// <returns>The text.</returns>
    public override string ToString() => string.Join(Environment.NewLine, [.. Nodes, .. Edges]);
}
