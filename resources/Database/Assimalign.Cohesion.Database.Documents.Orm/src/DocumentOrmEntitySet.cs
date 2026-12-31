using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Finds and queries the entities of one class in the collections of a Documents database, and notes changes for the next save.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
public sealed class DocumentOrmEntitySet<T> : IOrmNavigationEntitySet<T>
    where T : class, IOrmEntity<T>
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly EntitySet<T> _set;

    internal DocumentOrmEntitySet(UnitOfWork work, EntityMap map)
    {
        _set = new EntitySet<T>(work, map);
    }

    /// <inheritdoc />
    public Type ElementType => _set.ElementType;

    /// <inheritdoc />
    public Expression Expression => _set.Expression;

    /// <inheritdoc />
    public IOrmQueryProvider Provider => _set.Provider;

    IQueryProvider IQueryable.Provider => Provider;

    /// <inheritdoc />
    public IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(Expression<Func<T, TProperty?>> navigation)
        where TProperty : class, IOrmEntity<TProperty>
    {
        return _set.Include(navigation);
    }

    /// <inheritdoc />
    public IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(Expression<Func<T, IEnumerable<TProperty>?>> navigation)
        where TProperty : class, IOrmEntity<TProperty>
    {
        return _set.Include(navigation);
    }

    /// <inheritdoc />
    public ValueTask<T?> FindAsync(object[] keys, CancellationToken cancellationToken = default)
    {
        return _set.FindAsync(keys, cancellationToken);
    }

    /// <inheritdoc />
    public void Add(T entity) => _set.Add(entity);

    /// <inheritdoc />
    public void Update(T entity) => _set.Update(entity);

    /// <inheritdoc />
    public void Remove(T entity) => _set.Remove(entity);

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => _set.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _set.GetEnumerator();
}
