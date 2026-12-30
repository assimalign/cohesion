using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes the nodes that store an entity.
/// </summary>
public sealed class GraphOrmNode : IOrmStoreObject
{
    internal GraphOrmNode(string label, GraphOrmEntity entity, IReadOnlyList<GraphOrmProperty> properties)
    {
        Label = label;
        Entity = entity;
        Properties = properties;
    }

    /// <summary>
    /// Gets the label of the nodes in the database.
    /// </summary>
    public string Label { get; }

    /// <summary>
    /// Gets the entity.
    /// </summary>
    public GraphOrmEntity Entity { get; }

    /// <summary>
    /// Gets the property of each value, in the order of <c>Values</c>.
    /// </summary>
    public IReadOnlyList<GraphOrmProperty> Properties { get; }

    string IOrmStoreObject.Name => Label;

    IReadOnlyList<IOrmStoreMember> IOrmStoreObject.Members => Properties;

    /// <inheritdoc />
    public override string ToString()
        => $"(:{Label}{GraphOrmProperty.Describe(Properties)}) key ({string.Join(", ", Entity.Key.Select(GetName))})";

    private string GetName(IOrmEntityMember value) => Properties.First(property => property.Member == value).Name;
}
