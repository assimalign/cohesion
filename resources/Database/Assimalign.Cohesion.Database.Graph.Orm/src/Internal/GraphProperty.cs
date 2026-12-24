using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

internal sealed record GraphProperty(string Name, IOrmTypeMember Value, object? DiscriminatorValue)
{
    public override string ToString() => DiscriminatorValue is null ? Name : $"{Name} = {DiscriminatorValue}";

    public static string Describe(IReadOnlyList<GraphProperty> properties)
        => properties.Count == 0 ? string.Empty : $" {{{string.Join(", ", properties)}}}";
}
