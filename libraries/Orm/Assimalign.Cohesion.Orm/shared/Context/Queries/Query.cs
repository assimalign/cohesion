using System;
using System.Collections.Generic;
using System.Globalization;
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
        return Add<T>(new QueryStep.Where(predicate));
    }

    public IOrmQuery<T> Include<TOther>(Expression<Func<T, TOther?>> relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query = null)
        where TOther : class, IOrmEntity<TOther>
        => AddInclude(relationship, query);

    public IOrmQuery<T> Include<TOther>(Expression<Func<T, IEnumerable<TOther>?>> relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query = null)
        where TOther : class, IOrmEntity<TOther>
        => AddInclude(relationship, query);

    public IOrmQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: false, isFirst: true);

    public IOrmQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: true, isFirst: true);

    public IOrmQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: false, isFirst: false);

    public IOrmQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key) => AddOrder(key, isDescending: true, isFirst: false);

    public IOrmQuery<T> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Add<T>(new QueryStep.Skip(count));
    }

    public IOrmQuery<T> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Add<T>(new QueryStep.Take(count));
    }

    public IOrmQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Add<TResult>(new QueryStep.Select(selector));
    }

    public async ValueTask<List<T>> ToListAsync(CancellationToken cancellationToken = default)
        => await Work.QueryAsync<T>(Map, Steps, cancellationToken).ConfigureAwait(false);

    public async ValueTask<T?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
        => (await Work.QueryAsync<T>(Map, [.. Steps, new QueryStep.Take(1)], cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    public IAsyncEnumerable<T> AsAsyncEnumerable() => EnumerateAsync();

    private async IAsyncEnumerable<T> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The connection is free again before the first result, so that the loop can use the context.
        foreach (T result in await ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return result;
        }
    }

    private Query<TResult> Add<TResult>(QueryStep step) => new(Work, Map, [.. Steps, step]);

    private IOrmQuery<T> AddOrder(LambdaExpression key, bool isDescending, bool isFirst)
    {
        ArgumentNullException.ThrowIfNull(key);
        return isFirst || Steps.Any(step => step is QueryStep.OrderBy) ? Add<T>(new QueryStep.OrderBy(key, isDescending, isFirst))
            : throw new InvalidOperationException(ErrorMessages.OrderMissing);
    }

    private IOrmQuery<T> AddInclude<TOther>(LambdaExpression relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query)
        where TOther : class, IOrmEntity<TOther>
    {
        ArgumentNullException.ThrowIfNull(relationship);
        if (Steps.Any(step => step is QueryStep.Select))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.IncludeAfterSelect, relationship.Body));
        }

        string? name = PropertySelector.GetName(relationship);
        EntityLink link = Map.Links.FirstOrDefault(link => link.Index >= 0 && link.Navigation.Name == name)
            ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.IncludeNotRelationship,
                relationship.Body, Map.Accessor.Type.Name), nameof(relationship));
        IReadOnlyList<QueryStep> steps = [];
        if (query is not null)
        {
            Query<TOther>? nested = query(new Query<TOther>(Work, link.Target, [])) as Query<TOther>;
            if (nested is null || nested.Map != link.Target
                || nested.Steps.Any(step => step is QueryStep.Select || !link.IsCollection && step is not QueryStep.Include))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    link.IsCollection ? ErrorMessages.IncludeQueryInvalid : ErrorMessages.IncludeQueryNotNeeded, link), nameof(query));
            }

            steps = nested.Steps;
        }

        return Add<T>(new QueryStep.Include(link, steps));
    }
}
