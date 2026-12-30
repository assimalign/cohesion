namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes one direction of a relationship between two entities. A null list has not been loaded.
/// A null reference has not been loaded, or there is no related entity.
/// </summary>
/// <remarks>
/// It is a member of the entity class, because it can be a part of the key. How the relationship is stored, such as by a
/// foreign key, a join table or an edge, is in the class of the database.
/// </remarks>
public interface IOrmEntityNavigation : IOrmEntityMember
{
    /// <summary>
    /// Gets the entity where this navigation starts.
    /// </summary>
    IOrmEntity Source { get; }

    /// <summary>
    /// Gets the entity this navigation leads to.
    /// </summary>
    IOrmEntity Target { get; }

    /// <summary>
    /// Gets the navigation back to the source, even when the target has no corresponding property.
    /// </summary>
    IOrmEntityNavigation Inverse { get; }

    /// <summary>
    /// Gets whether the navigation leads to a collection of entities.
    /// </summary>
    bool IsCollection { get; }

    /// <summary>
    /// Gets whether the source holds the reference. The many side holds it in a one-to-many
    /// relationship. Neither side holds it in a many-to-many relationship.
    /// </summary>
    /// <remarks>
    /// See <see cref="OrmRelationshipBuilder{TEntity, TRelated, TRelationship}.WithOne"/> for how the build chooses the dependent class.
    /// </remarks>
    bool IsOnDependent { get; }

    /// <summary>
    /// Gets whether the source has no property for this navigation. In that case it is named after the target.
    /// </summary>
    bool IsShadow { get; }
}
