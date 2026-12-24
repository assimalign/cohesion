using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a database query. Each composition method returns a new query.
/// </summary>
/// <typeparam name="T">The type of each result.</typeparam>
/// <remarks>
/// Nothing is sent until <see cref="ToListAsync"/>, <see cref="FirstOrDefaultAsync"/> or enumeration of
/// <see cref="AsAsyncEnumerable"/>. C# query syntax binds <c>from</c>, <c>where</c>, <c>orderby</c> and
/// <c>select</c> to these methods. The query implements neither <c>IQueryable&lt;T&gt;</c> nor
/// <c>IAsyncEnumerable&lt;T&gt;</c> so unsupported operators fail to compile. An expression the database
/// cannot evaluate throws <see cref="NotSupportedException"/> when the query is sent. It never runs in memory.
/// When the database refuses a query, the exception of its client reaches the caller.
/// </remarks>
public interface IOrmQuery<T>
{
    /// <summary>
    /// Filters the results by a condition.
    /// </summary>
    /// <param name="predicate">The condition each result must satisfy.</param>
    /// <returns>A new query with the filter.</returns>
    IOrmQuery<T> Where(Expression<Func<T, bool>> predicate);

    /// <summary>
    /// Loads one related entity in the same request.
    /// </summary>
    /// <typeparam name="TOther">The related entity class.</typeparam>
    /// <param name="relationship">The property to load.</param>
    /// <param name="query">An optional nested query that can only include further relationships.</param>
    /// <returns>A new query that includes the relationship.</returns>
    /// <exception cref="ArgumentException">
    /// The selector does not name a relationship property of the entity, or the nested query does
    /// more than include further relationships. Filtering, ordering and limiting are available
    /// only in the nested query for a collection.
    /// </exception>
    /// <exception cref="InvalidOperationException">The query already has a <see cref="Select{TResult}"/>.</exception>
    IOrmQuery<T> Include<TOther>(Expression<Func<T, TOther?>> relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query = null)
        where TOther : class, IOrmEntity<TOther>;

    /// <summary>
    /// Loads a collection of related entities in the same request.
    /// </summary>
    /// <typeparam name="TOther">The related entity class.</typeparam>
    /// <param name="relationship">The property to load.</param>
    /// <param name="query">An optional nested query that can include further relationships and filter, order and limit the related entities.</param>
    /// <returns>A new query that includes the relationship.</returns>
    /// <exception cref="ArgumentException">
    /// The selector does not name a relationship property of the entity. Put filtering, ordering
    /// and limiting in the nested query and keep the selector to the property itself.
    /// </exception>
    /// <exception cref="InvalidOperationException">The query already has a <see cref="Select{TResult}"/>.</exception>
    IOrmQuery<T> Include<TOther>(Expression<Func<T, IEnumerable<TOther>?>> relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query = null)
        where TOther : class, IOrmEntity<TOther>;

    /// <summary>
    /// Sorts the results in ascending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    IOrmQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Sorts the results in descending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    IOrmQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Sorts results that tie under the preceding ordering in ascending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    /// <exception cref="InvalidOperationException">No ordering precedes this method.</exception>
    IOrmQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Sorts results that tie under the preceding ordering in descending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    /// <exception cref="InvalidOperationException">No ordering precedes this method.</exception>
    IOrmQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Skips the specified number of results from the start of the sequence.
    /// </summary>
    /// <param name="count">The number of results to skip.</param>
    /// <returns>A new query that skips these results.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    IOrmQuery<T> Skip(int count);

    /// <summary>
    /// Takes up to the specified number of results from the start of the sequence.
    /// </summary>
    /// <param name="count">The number of results to take.</param>
    /// <returns>A new query with this limit applied.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    IOrmQuery<T> Take(int count);

    /// <summary>
    /// Projects each result into a new shape.
    /// </summary>
    /// <typeparam name="TResult">The projected result type.</typeparam>
    /// <param name="selector">The expression that shapes each result.</param>
    /// <returns>A new query of the projected results.</returns>
    IOrmQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector);

    /// <summary>
    /// Executes the query and collects its results.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>All results in query order.</returns>
    /// <exception cref="NotSupportedException">The database cannot evaluate an expression in the query.</exception>
    /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
    /// <exception cref="OperationCanceledException">The query was cancelled.</exception>
    ValueTask<List<T>> ToListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the query for its first result.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The first result, or the default value of <typeparamref name="T"/> if there are none.</returns>
    /// <exception cref="NotSupportedException">The database cannot evaluate an expression in the query.</exception>
    /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
    /// <exception cref="OperationCanceledException">The query was cancelled.</exception>
    ValueTask<T?> FirstOrDefaultAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends the query when the returned sequence is enumerated and yields the results one at a time.
    /// </summary>
    /// <remarks>
    /// Use <c>WithCancellation</c> to pass a cancellation token. This method leaves the query. Operators
    /// that follow it run in memory on the results. Put them before it for the database to execute them.
    /// </remarks>
    /// <returns>An asynchronous sequence of the results in query order.</returns>
    /// <exception cref="OperationCanceledException">Enumeration was cancelled.</exception>
    /// <exception cref="NotSupportedException">The database cannot evaluate an expression when enumeration begins.</exception>
    /// <exception cref="InvalidOperationException">The context is saving, or a stored value does not fit its property.</exception>
    IAsyncEnumerable<T> AsAsyncEnumerable();
}
