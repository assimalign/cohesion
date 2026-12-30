using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes the edges of a relationship between nodes, or those that store an entity of their own.
/// </summary>
public sealed class GraphOrmEdge
{
    internal GraphOrmEdge(string name, GraphOrmNavigation from, GraphOrmNavigation to, GraphOrmEntityType? entity,
        IReadOnlyList<GraphOrmProperty> properties)
    {
        Name = name;
        From = from;
        To = to;
        Entity = entity;
        Properties = properties;
    }

    /// <summary>
    /// Gets the type of the edges in the database, such as <c>FOLLOWS</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the navigation that leads to the node where the edge starts.
    /// </summary>
    public GraphOrmNavigation From { get; }

    /// <summary>
    /// Gets the navigation that leads to the node where the edge ends.
    /// </summary>
    public GraphOrmNavigation To { get; }

    /// <summary>
    /// Gets the entity that the edge stores, or <see langword="null"/> when it only connects two nodes.
    /// </summary>
    public GraphOrmEntityType? Entity { get; }

    /// <summary>
    /// Gets the property of each value of the entity, in the order of <c>Values</c>.
    /// </summary>
    public IReadOnlyList<GraphOrmProperty> Properties { get; }

    /// <inheritdoc />
    public override string ToString()
    {
        string line = $"(:{From.Target.Node?.Label})-[:{Name}{GraphOrmProperty.Describe(Properties)}]->(:{To.Target.Node?.Label})";
        return Entity is null ? line : $"{line} key ({string.Join(", ", Entity.Key.Select(GetName))})";
    }

    private string GetName(IOrmTypeMember part) => part == From ? "from" : part == To ? "to"
        : Properties.First(property => property.Member == part).Name;
}
