using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm.Tests;

internal sealed class RecordingQuery<T> : IOrmQuery<T>
{
    public RecordingQuery(List<string> calls)
    {
        Calls = calls;
    }

    public List<string> Calls { get; }

    public IOrmQuery<T> Where(Expression<Func<T, bool>> predicate) => Record(nameof(Where));

    public IOrmQuery<T> Include<TOther>(Expression<Func<T, TOther?>> relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query = null)
        where TOther : class, IOrmEntity<TOther>
    {
        var next = Record($"One {typeof(TOther).Name}");
        query?.Invoke(new RecordingQuery<TOther>(Calls));
        return next;
    }

    public IOrmQuery<T> Include<TOther>(Expression<Func<T, IEnumerable<TOther>?>> relationship, Func<IOrmQuery<TOther>, IOrmQuery<TOther>>? query = null)
        where TOther : class, IOrmEntity<TOther>
    {
        var next = Record($"Many {typeof(TOther).Name}");
        query?.Invoke(new RecordingQuery<TOther>(Calls));
        return next;
    }

    public IOrmQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(OrderBy));

    public IOrmQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(OrderByDescending));

    public IOrmQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(ThenBy));

    public IOrmQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key) => Record(nameof(ThenByDescending));

    public IOrmQuery<T> Skip(int count) => Record(nameof(Skip));

    public IOrmQuery<T> Take(int count) => Record(nameof(Take));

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

    public IAsyncEnumerable<T> AsAsyncEnumerable() => throw new NotSupportedException();

    private IOrmQuery<T> Record(string call)
    {
        Calls.Add(call);
        return new RecordingQuery<T>(Calls);
    }
}
