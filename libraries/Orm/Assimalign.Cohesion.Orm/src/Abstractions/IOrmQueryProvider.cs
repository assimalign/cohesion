using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Adds the calls that do not block to the query provider of LINQ. The ORM of each database implements it.
/// </summary>
public interface IOrmQueryProvider : IQueryProvider
{
    /// <summary>
    /// Executes a query and collects its results.
    /// </summary>
    /// <typeparam name="TElement">The type of each result.</typeparam>
    /// <param name="expression">The query.</param>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>All results in query order.</returns>
    /// <exception cref="NotSupportedException">The database cannot evaluate the query.</exception>
    ValueTask<List<TElement>> QueryAsync<TElement>(Expression expression, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a query that returns one value, such as the number of its results.
    /// </summary>
    /// <typeparam name="TResult">The type of the value.</typeparam>
    /// <param name="expression">The query, which ends with the <see cref="Queryable"/> method that returns the value.</param>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The value.</returns>
    /// <exception cref="NotSupportedException">The database cannot evaluate the query.</exception>
    ValueTask<TResult> ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default);
}
