using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Gives access to the values of an entity in a query. Each database adds how it writes them, and how it follows a
/// relationship to another entity.
/// </summary>
internal sealed partial class EntitySource
{
    public QuerySelect Select { get; }

    public EntityMap Map { get; }

    /// <summary>
    /// Gets whether there can be no entity. Its values are null then.
    /// </summary>
    public bool IsOptional { get; }

    /// <summary>
    /// Gets the related entities that an expression used, so that each of them is joined only once.
    /// </summary>
    public Dictionary<EntityLink, EntitySource> References { get; } = [];

    /// <summary>
    /// Gets the values that tell whether two entities are the same.
    /// </summary>
    public partial IReadOnlyList<ValueNode> Key { get; }

    /// <summary>
    /// Gets the text for a value that is null when there is no entity.
    /// </summary>
    public partial string Presence { get; }

    /// <summary>
    /// Starts a query with the entities of a class.
    /// </summary>
    /// <param name="select">The query without any source.</param>
    /// <param name="map">The class.</param>
    /// <returns>The entities.</returns>
    public static partial EntitySource Create(QuerySelect select, EntityMap map);

    public partial ValueNode GetValue(int slot);

    /// <summary>
    /// Follows a relationship to one entity.
    /// </summary>
    /// <param name="link">The relationship.</param>
    /// <returns>The related entity. It is joined when a value is used that this one does not have itself.</returns>
    public partial EntitySource GetReference(EntityLink link);

    /// <summary>
    /// Finds the same entity in a <c>SELECT</c> that continues on this one.
    /// </summary>
    /// <param name="select">The other <c>SELECT</c>.</param>
    /// <returns>The entity there.</returns>
    public partial EntitySource Import(QuerySelect select);
}
