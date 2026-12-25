using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

internal sealed record GraphModel(IOrmModel Model, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges,
    IReadOnlyDictionary<Type, EntityMap> Maps) : IOrmModel
{
    public IReadOnlyList<IOrmType> Types => Model.Types;

    public IReadOnlyList<IOrmEntityType> Entities => Model.Entities;

    public IReadOnlyList<IOrmEntityNavigation> Relationships => Model.Relationships;

    public override string ToString() => string.Join(Environment.NewLine, Nodes.Select(node => node.ToString()).Concat(Edges.Select(DescribeEdge)));

    private string DescribeEdge(GraphEdge edge)
    {
        string line = $"(:{GetLabel(edge.From.Target)})-[:{edge.Name}{GraphProperty.Describe(edge.Properties)}]->(:{GetLabel(edge.To.Target)})";
        return edge.Entity is null ? line : $"{line} key ({string.Join(", ", edge.Entity.Key.Select(KeyName))})";

        string KeyName(IOrmTypeMember part) => part == edge.From ? "from" : part == edge.To ? "to"
            : edge.Properties.First(property => property.Value == part).Name;
    }

    private string GetLabel(IOrmEntityType entity) => Nodes.First(node => node.Entity == entity).Label;
}
