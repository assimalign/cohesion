using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;


/// <summary>
/// Finds entities by key and notes changes for the context to save.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
public interface IOrmEntitySet<T> where T : class, IOrmEntity<T>
{
    /// <summary>
    /// Finds an entity by key without loading its relationships.
    /// </summary>
    /// <param name="keys">
    /// The parts in the order of <see cref="IOrmEntityType.Key"/>. A value takes the type of its property,
    /// such as <c>UserId</c>, even if it is stored as another type. Supply the key of the related entity
    /// for a part that is a relationship. A related key with several values takes its own <c>object[]</c>.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the lookup.</param>
    /// <returns>The entity, or <see langword="null"/> when no entity has that key.</returns>
    /// <exception cref="ArgumentException">The number or type of the keys is wrong. This is checked before sending anything.</exception>
    /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
    /// <exception cref="OperationCanceledException">The lookup was cancelled.</exception>
    ValueTask<T?> FindAsync(object[] keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Notes the entity for insertion, together with the entities it leads to that this context has neither
    /// loaded nor noted. Sends nothing to the database.
    /// </summary>
    /// <param name="entity">The entity to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The entity is already stored, or the context is saving.</exception>
    void Add(T entity);

    /// <summary>
    /// Notes the entity for an update without sending anything to the database. An entity that this context
    /// loaded needs no call, because saving finds what changed in it.
    /// </summary>
    /// <remarks>
    /// A relationship that is null and was not loaded stays as it is stored.
    /// So does a value that the entity's model does not have, unless it was set.
    /// </remarks>
    /// <param name="entity">The entity to update.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The entity has no key, this context has another object for the same entity, or it is saving.
    /// </exception>
    void Update(T entity);

    /// <summary>
    /// Notes the entity for removal at the next save without sending anything to the database.
    /// </summary>
    /// <param name="entity">The entity to remove. Its key is enough.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The entity has no key, or the context is saving.</exception>
    void Remove(T entity);
}
