using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Collects the calls on a query until it is sent.
/// </summary>
/// <typeparam name="T">The type of each result.</typeparam>
internal class Query<T> : IOrmQuery<T>
{
    public Query(UnitOfWork work, EntityMap map, IReadOnlyList<QueryStep> steps)
    {
        Work = work;
        Map = map;
        Steps = steps;
    }

    public UnitOfWork Work { get; }

    public EntityMap Map { get; }

    public IReadOnlyList<QueryStep> Steps { get; }

    public IOrmQuery<T> Where(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return Continue(new QueryStep.Where(predicate));
    }

    public IOrmQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: false, isFirst: true);

    public IOrmQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: true, isFirst: true);

    public IOrmQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: false, isFirst: false);

    public IOrmQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: true, isFirst: false);

    public IOrmQuery<T> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Continue(new QueryStep.Skip(Expression.Constant(count)));
    }

    public IOrmQuery<T> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Continue(new QueryStep.Take(Expression.Constant(count)));
    }

    public IOrmQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new Query<TResult>(Work, Map, [.. Steps, new QueryStep.Select(selector)]);
    }

    public async ValueTask<List<T>> ToListAsync(CancellationToken cancellationToken = default)
        => await Work.QueryAsync<T>(Map, Steps, cancellationToken).ConfigureAwait(false);

    public async ValueTask<T?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
        => (await Work.QueryAsync<T>(Map, Continue(new QueryStep.Take(Expression.Constant(1))).Steps, cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
        => checked((int)await Work.CountAsync(Map, Steps, cancellationToken).ConfigureAwait(false));

    public async ValueTask<bool> AnyAsync(CancellationToken cancellationToken = default)
        => await Work.CountAsync(Map, Continue(new QueryStep.Take(Expression.Constant(1))).Steps, cancellationToken).ConfigureAwait(false) > 0;

    public IAsyncEnumerable<T> AsAsyncEnumerable() => EnumerateAsync();

    /// <summary>
    /// Creates the query that goes on with one more call.
    /// </summary>
    /// <param name="step">The call.</param>
    /// <returns>The new query.</returns>
    protected virtual Query<T> Continue(QueryStep step) => new(Work, Map, [.. Steps, step]);

    private async IAsyncEnumerable<T> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The connection is free again before the first result, so that the loop can use the context.
        foreach (T result in await ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return result;
        }
    }

    private Query<T> AddOrder(LambdaExpression key, bool isDescending, bool isFirst)
    {
        ArgumentNullException.ThrowIfNull(key);
        return isFirst || Steps.Any(step => step is QueryStep.OrderBy) ? Continue(new QueryStep.OrderBy(key, isDescending, isFirst))
            : throw new InvalidOperationException(ErrorMessages.OrderMissing);
    }
}
