using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Finds the entities of a class by key, and notes changes for the context to save.
/// </summary>
/// <remarks>
/// The database has no query language, so a set has no <c>Where</c>. It finds an entity by its key, alone or with everything
/// that is stored under it.
/// </remarks>
/// <typeparam name="T">The entity class.</typeparam>
[DebuggerDisplay("KeyValueOrmEntitySet")]
[DebuggerTypeProxy(typeof(KeyValueOrmEntitySet<>.DebugView))]
public sealed class KeyValueOrmEntitySet<T> : IOrmEntitySet<T>
    where T : class, IOrmEntity<T>
{
    private readonly UnitOfWork _work;
    private readonly EntityMap _map;

    internal KeyValueOrmEntitySet(UnitOfWork work, EntityMap map)
    {
        _work = work;
        _map = map;
    }

    /// <inheritdoc />
    /// <exception cref="KeyValueClientException">The database refused the request or cannot be reached.</exception>
    public async ValueTask<T?> FindAsync(object[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        EntityKey key = _map.CreateKey(keys);
        return (T?)(_work.TryFind(_map, key, out object? known) ? known
            : await _work.FindAsync(_map, key, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Finds an entity by key and loads everything that is stored under it, at every depth, such as a cart with its items and
    /// their notes.
    /// </summary>
    /// <remarks>
    /// One request reads all of it, so the result shows a single state of the database. The items of a list are in the order of their
    /// keys. An entity that this context already knows is read again and keeps its values.
    /// </remarks>
    /// <param name="keys">The parts of the key, as for <see cref="FindAsync"/>.</param>
    /// <param name="cancellationToken">A token to cancel the lookup.</param>
    /// <returns>The entity, or <see langword="null"/> when no entity has that key.</returns>
    /// <exception cref="ArgumentException">The number or type of the keys is wrong. This is checked before sending anything.</exception>
    /// <exception cref="InvalidOperationException">The context is saving, or a stored key or value does not fit its property.</exception>
    /// <exception cref="OperationCanceledException">The lookup was cancelled.</exception>
    /// <exception cref="KeyValueClientException">The database refused the request or cannot be reached.</exception>
    public async ValueTask<T?> FindWithChildrenAsync(object[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return (T?)await _work.FindWithChildrenAsync(_map, _map.CreateKey(keys), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Add(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _work.Add(_map, entity);
    }

    /// <inheritdoc />
    public void Update(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _work.Update(_map, entity);
    }

    /// <inheritdoc />
    public void Remove(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _work.Remove(_map, entity);
    }

    private sealed class DebugView
    {
        private readonly KeyValueOrmEntitySet<T> _set;

        public DebugView(KeyValueOrmEntitySet<T> set)
        {
            _set = set;
        }

        public string Key => _set._map.Place;
    }
}
