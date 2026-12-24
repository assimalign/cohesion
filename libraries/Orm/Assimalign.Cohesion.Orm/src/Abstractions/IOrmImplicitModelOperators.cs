namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Converts a model to its entity and back by assignment, as in <c>UserEntity entity = user;</c>.
/// </summary>
/// <remarks>
/// The build implements this interface on each entity it writes for a model listed with <see cref="OrmEntityAttribute"/>.
/// A conversion declared in your partial class replaces the generated one.
/// A generated conversion also accepts <see langword="null"/> and returns it.
/// Values are shared, also a list of values. A list of entities becomes a new list.
/// An unlisted derived class is converted to an entity as its listed base class only when no other model
/// in that hierarchy is listed.
/// </remarks>
/// <typeparam name="T">The model class.</typeparam>
/// <typeparam name="TEntity">The entity generated for the model.</typeparam>
public interface IOrmImplicitModelOperators<T, TEntity>
    where TEntity : class, IOrmImplicitModelOperators<T, TEntity>, IOrmEntity<TEntity>
{
    /// <summary>
    /// Creates a model from an entity.
    /// </summary>
    /// <param name="entity">The entity to convert.</param>
    /// <returns>The corresponding model.</returns>
    /// <exception cref="System.InvalidOperationException">The entity has no model of its own and its named base class is abstract.</exception>
    static abstract implicit operator T(TEntity entity);

    /// <summary>
    /// Creates an entity from a model. Members absent from the model keep their defaults.
    /// </summary>
    /// <param name="model">The model to convert.</param>
    /// <returns>The corresponding entity.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The model has no entity of its own and more than one model in its hierarchy is listed.
    /// </exception>
    static abstract implicit operator TEntity(T model);
}
