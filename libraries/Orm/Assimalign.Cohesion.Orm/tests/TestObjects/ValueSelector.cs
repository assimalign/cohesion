using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm.Tests;

internal sealed class ValueSelector<TEntity> : OrmEntityBuilder<TEntity, IOrmEntityNavigation>
    where TEntity : class, IOrmEntity<TEntity>
{
    public ValueSelector(OrmModelBuilder model)
        : base(model, null, (navigation, _) => navigation)
    {
    }

    public IReadOnlyList<IOrmEntityMember> Values => Entity.Values;

    public IReadOnlyList<IOrmEntityMember> Select(Expression<Func<TEntity, object?>> property) => GetValues(property);
}
