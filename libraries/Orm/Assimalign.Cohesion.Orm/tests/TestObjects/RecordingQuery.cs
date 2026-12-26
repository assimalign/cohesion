using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm.Tests;

internal class RecordingQuery<T> : IOrmNavigationQuery<T>
{
    public RecordingQuery(List<string> calls)
    {
        Calls = calls;
    }

    public List<string> Calls { get; }

    public IOrmNavigationQuery<T, TNavigation> Include<TNavigation>(Expression<Func<T, TNavigation?>> navigation)
        where TNavigation : class, IOrmEntity<TNavigation>
        => RecordInclude<TNavigation>("One");

    public IOrmNavigationQuery<T, TNavigation> Include<TNavigation>(Expression<Func<T, IEnumerable<TNavigation>?>> navigation)
        where TNavigation : class, IOrmEntity<TNavigation>
        => RecordInclude<TNavigation>("Many");

    public IOrmNavigationQuery<T> Where(Expression<Func<T, bool>> predicate) => Record(nameof(Where));

    public IOrmNavigationQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(OrderBy));

    public IOrmNavigationQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(OrderByDescending));

    public IOrmNavigationQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(ThenBy));

    public IOrmNavigationQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(ThenByDescending));

    public IOrmNavigationQuery<T> Skip(int count) => Record(nameof(Skip));

    public IOrmNavigationQuery<T> Take(int count) => Record(nameof(Take));

    IOrmQuery<T> IOrmQuery<T>.Where(Expression<Func<T, bool>> predicate) => Where(predicate);

    IOrmQuery<T> IOrmQuery<T>.OrderBy<TKey>(Expression<Func<T, TKey>> key) => OrderBy(key);

    IOrmQuery<T> IOrmQuery<T>.OrderByDescending<TKey>(Expression<Func<T, TKey>> key) => OrderByDescending(key);

    IOrmQuery<T> IOrmQuery<T>.ThenBy<TKey>(Expression<Func<T, TKey>> key) => ThenBy(key);

    IOrmQuery<T> IOrmQuery<T>.ThenByDescending<TKey>(Expression<Func<T, TKey>> key) => ThenByDescending(key);

    IOrmQuery<T> IOrmQuery<T>.Skip(int count) => Skip(count);

    IOrmQuery<T> IOrmQuery<T>.Take(int count) => Take(count);

    public IOrmQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        Calls.Add(nameof(Select));
        return new RecordingQuery<TResult>(Calls);
    }

    public ValueTask<List<T>> ToListAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(ToListAsync));
        return new ValueTask<List<T>>(new List<T>());
    }

    public ValueTask<T?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(FirstOrDefaultAsync));
        return default;
    }

    public ValueTask<int> CountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public ValueTask<bool> AnyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<T> AsAsyncEnumerable() => throw new NotSupportedException();

    protected RecordingQuery<T, TNavigation> RecordInclude<TNavigation>(string kind)
    {
        Calls.Add($"{kind} {typeof(TNavigation).Name}");
        return new RecordingQuery<T, TNavigation>(Calls);
    }

    private RecordingQuery<T> Record(string call)
    {
        Calls.Add(call);
        return new RecordingQuery<T>(Calls);
    }
}
