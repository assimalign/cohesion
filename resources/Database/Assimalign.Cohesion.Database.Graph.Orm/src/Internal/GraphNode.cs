using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

internal sealed class GraphNode
{
    public GraphNode(string label, IOrmEntityType entity, IReadOnlyList<GraphProperty> properties)
    {
        Label = label;
        Entity = entity;
        Properties = properties;
        Key = [.. entity.Key.Select(value => properties.First(property => property.Value == value))];
    }

    public string Label { get; }

    public IOrmEntityType Entity { get; }

    public IReadOnlyList<GraphProperty> Properties { get; }

    public IReadOnlyList<GraphProperty> Key { get; }

    public override string ToString() => $"(:{Label}{GraphProperty.Describe(Properties)}) key ({string.Join(", ", Key.Select(property => property.Name))})";
}
