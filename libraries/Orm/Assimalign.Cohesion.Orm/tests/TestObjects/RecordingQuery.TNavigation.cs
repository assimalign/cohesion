using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm.Tests;

internal sealed class RecordingQuery<T, TNavigation> : RecordingQuery<T>, IOrmNavigationQuery<T, TNavigation>
{
    public RecordingQuery(List<string> calls)
        : base(calls)
    {
    }

    public IOrmNavigationQuery<T, TNested> ThenInclude<TNested>(Expression<Func<TNavigation, TNested?>> navigation)
        where TNested : class, IOrmEntity<TNested>
        => RecordInclude<TNested>("Then one");

    public IOrmNavigationQuery<T, TNested> ThenInclude<TNested>(Expression<Func<TNavigation, IEnumerable<TNested>?>> navigation)
        where TNested : class, IOrmEntity<TNested>
        => RecordInclude<TNested>("Then many");
}
