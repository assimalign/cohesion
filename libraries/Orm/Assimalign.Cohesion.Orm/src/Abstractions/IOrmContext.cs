using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Groups the sets of one database into a unit of work with one save for all of them.
/// Disposing the context drops changes that were not saved.
/// </summary>
public interface IOrmContext : IAsyncDisposable
{
    /// <summary>
    /// Gets the model shared by all sets in this context.
    /// </summary>
    IOrmModel Model { get; }

    /// <summary>
    /// Gets the set for an entity class.
    /// </summary>
    /// <typeparam name="T">The entity class.</typeparam>
    /// <returns>The set in this unit of work.</returns>
    /// <exception cref="InvalidOperationException">The entity class is absent from the model.</exception>
    IOrmEntitySet<T> Set<T>() where T : class, IOrmEntity<T>;

    /// <summary>
    /// Stores what the sets noted and what changed in the entities this context loaded, together or not at all.
    /// Success clears the noted changes.
    /// </summary>
    /// <remarks>
    /// When the save fails, nothing is stored and all changes remain noted for another attempt. After
    /// <see cref="OrmErrorCode.OutcomeUnknown"/> and after a cancellation, the changes may or may not be stored.
    /// </remarks>
    /// <param name="cancellationToken">A token to cancel the save.</param>
    /// <returns>The number of entities saved.</returns>
    /// <exception cref="OrmException">The changes were not stored. <see cref="OrmException.Code"/> tells why.</exception>
    /// <exception cref="InvalidOperationException">
    /// The changes contradict each other, or do not tell enough to store them. Or the context is in use by another save or by a query.
    /// </exception>
    /// <exception cref="OperationCanceledException">The save was cancelled.</exception>
    ValueTask<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
