using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm.Tests;

/// <summary>
/// Is a query that no entity set made, so no <see cref="IOrmQueryProvider"/> executes it.
/// </summary>
/// <typeparam name="T">The type of each result.</typeparam>
internal sealed class OtherQuery<T> : IQueryable<T>
{
    public Type ElementType => typeof(T);

    public Expression Expression => Expression.Constant(this);

    public IQueryProvider Provider => null!;

    public IEnumerator<T> GetEnumerator() => throw new NotSupportedException();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
