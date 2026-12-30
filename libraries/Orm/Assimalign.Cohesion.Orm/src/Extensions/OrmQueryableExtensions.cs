using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Adds to LINQ what a database needs: related entities in the same request, and results without blocking.
/// </summary>
/// <remarks>
/// Nothing is sent before one of the asynchronous calls. A call of LINQ that the database cannot evaluate, and one that
/// blocks, such as <c>ToList</c> or <c>foreach</c>, throws <see cref="NotSupportedException"/>. It never runs in memory.
/// When the database refuses a query, the exception of its client reaches the caller.
/// </remarks>
public static class OrmQueryableExtensions
{
    extension<T>(IQueryable<T> query) where T : class, IOrmEntity<T>
    {
        /// <summary>
        /// Loads one related entity in the same request, also after a call of LINQ such as <c>Where</c>.
        /// </summary>
        /// <typeparam name="TProperty">The class of the related entity.</typeparam>
        /// <param name="navigation">The property to load, or a path through several properties that loads each of them.</param>
        /// <returns>The query with the relationship. It can go on with the related entity.</returns>
        /// <exception cref="ArgumentException"><paramref name="navigation"/> does not name a relationship of the entity.</exception>
        /// <exception cref="NotSupportedException">The query is not one of an <see cref="IOrmNavigationEntitySet{T}"/>, or a <c>Select</c> comes before.</exception>
        public IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(Expression<Func<T, TProperty?>> navigation)
            where TProperty : class, IOrmEntity<TProperty>
        {
            return GetNavigationSet(query).Include(navigation);
        }

        /// <summary>
        /// Loads a list of related entities in the same request, also after a call of LINQ such as <c>Where</c>.
        /// </summary>
        /// <typeparam name="TProperty">The class of the related entities.</typeparam>
        /// <param name="navigation">
        /// The property to load, and what to load of it for each entity, with the calls that
        /// <see cref="IOrmNavigationEntitySet{T}.Include{TProperty}(Expression{Func{T, IEnumerable{TProperty}}})"/> allows.
        /// </param>
        /// <returns>The query with the relationship. It can go on with the related entities.</returns>
        /// <exception cref="ArgumentException"><paramref name="navigation"/> is not one that the set allows.</exception>
        /// <exception cref="NotSupportedException">The query is not one of an <see cref="IOrmNavigationEntitySet{T}"/>, or a <c>Select</c> comes before.</exception>
        public IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(Expression<Func<T, IEnumerable<TProperty>?>> navigation)
            where TProperty : class, IOrmEntity<TProperty>
        {
            return GetNavigationSet(query).Include(navigation);
        }
    }

    // The results of a Select are not always entities, so these take a query of anything.
    extension<T>(IQueryable<T> query)
    {
        /// <summary>
        /// Executes the query and collects its results.
        /// </summary>
        /// <param name="cancellationToken">A token to cancel the query.</param>
        /// <returns>All results in query order.</returns>
        /// <exception cref="NotSupportedException">The query is not one of an entity set, or the database cannot evaluate it.</exception>
        /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
        /// <exception cref="OperationCanceledException">The query was cancelled.</exception>
        public ValueTask<List<T>> ToListAsync(CancellationToken cancellationToken = default)
        {
            return GetProvider(query).QueryAsync<T>(query.Expression, cancellationToken);
        }

        /// <summary>
        /// Executes the query for its first result.
        /// </summary>
        /// <param name="cancellationToken">A token to cancel the query.</param>
        /// <returns>The first result, or the default value of <typeparamref name="T"/> if there are none.</returns>
        /// <exception cref="NotSupportedException">The query is not one of an entity set, or the database cannot evaluate it.</exception>
        /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
        /// <exception cref="OperationCanceledException">The query was cancelled.</exception>
        public ValueTask<T?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(query, Queryable.FirstOrDefault, cancellationToken);
        }

        /// <summary>
        /// Executes the query for the number of its results, without returning them.
        /// </summary>
        /// <remarks>
        /// Conditions and pages change the number. Orderings, projections and related entities do not, so the database does
        /// not evaluate them.
        /// </remarks>
        /// <param name="cancellationToken">A token to cancel the query.</param>
        /// <returns>The number of results that <c>ToListAsync</c> would return.</returns>
        /// <exception cref="NotSupportedException">The query is not one of an entity set, or the database cannot evaluate it.</exception>
        /// <exception cref="InvalidOperationException">The context is saving.</exception>
        /// <exception cref="OverflowException">The number is larger than <see cref="int.MaxValue"/>.</exception>
        /// <exception cref="OperationCanceledException">The query was cancelled.</exception>
        public ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(query, Queryable.Count, cancellationToken);
        }

        /// <summary>
        /// Executes the query to find out whether it has a result, without returning one.
        /// </summary>
        /// <param name="cancellationToken">A token to cancel the query.</param>
        /// <returns><see langword="true"/> if there is at least one result; otherwise, <see langword="false"/>.</returns>
        /// <exception cref="NotSupportedException">The query is not one of an entity set, or the database cannot evaluate it.</exception>
        /// <exception cref="InvalidOperationException">The context is saving.</exception>
        /// <exception cref="OperationCanceledException">The query was cancelled.</exception>
        public ValueTask<bool> AnyAsync(CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(query, Queryable.Any, cancellationToken);
        }

        /// <summary>
        /// Sends the query when the returned sequence is enumerated and yields the results one at a time.
        /// </summary>
        /// <remarks>
        /// Use <c>WithCancellation</c> to pass a cancellation token. This method leaves the query. Operators that follow it
        /// run in memory on the results. Put them before it for the database to execute them.
        /// </remarks>
        /// <returns>An asynchronous sequence of the results in query order.</returns>
        /// <exception cref="NotSupportedException">The query is not one of an entity set, or the database cannot evaluate it.</exception>
        /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
        /// <exception cref="OperationCanceledException">Enumeration was cancelled.</exception>
        public IAsyncEnumerable<T> AsAsyncEnumerable()
        {
            return EnumerateAsync<T>(GetProvider(query), query.Expression);
        }
    }

    private static IOrmQueryProvider GetProvider<T>(IQueryable<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Provider as IOrmQueryProvider ?? throw new NotSupportedException(ErrorMessages.QueryNotFromEntitySet);
    }

    // The provider gets the call of LINQ that would block, as Queryable passes it on.
    private static ValueTask<TResult> ExecuteAsync<T, TResult>(IQueryable<T> query, Func<IQueryable<T>, TResult> method, CancellationToken cancellationToken)
    {
        return GetProvider(query).ExecuteAsync<TResult>(Expression.Call(method.Method, query.Expression), cancellationToken);
    }

    private static async IAsyncEnumerable<T> EnumerateAsync<T>(IOrmQueryProvider provider, Expression expression,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The connection is free again before the first result, so that the loop can use the context.
        foreach (T result in await provider.QueryAsync<T>(expression, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return result;
        }
    }

    // A database that can navigate gives this interface to its sets, and to every query on them whose results are still the entities.
    private static IOrmNavigationEntitySet<T> GetNavigationSet<T>(IQueryable<T> query)
        where T : class, IOrmEntity<T>
    {
        ArgumentNullException.ThrowIfNull(query);
        return query as IOrmNavigationEntitySet<T>
            ?? throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.IncludeNotNavigable, typeof(T).Name));
    }
}
