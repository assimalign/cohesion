using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes a property of a node or an edge.
/// </summary>
public sealed class GraphOrmProperty : IOrmStoreMember
{
    internal GraphOrmProperty(string name, IOrmEntityMember member)
    {
        Name = name;
        Member = member;
    }

    /// <summary>
    /// Gets the name of the property in the database, such as <c>infoSurname</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the member of the entity that the property stores, such as <c>Info.Surname</c>.
    /// </summary>
    public IOrmEntityMember Member { get; }

    /// <inheritdoc />
    public override string ToString() => Name;

    internal static string Describe(IReadOnlyList<GraphOrmProperty> properties)
        => properties.Count == 0 ? string.Empty : $" {{{string.Join(", ", properties)}}}";
}
