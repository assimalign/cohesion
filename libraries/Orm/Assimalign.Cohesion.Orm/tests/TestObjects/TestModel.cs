using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Tests;

internal sealed record TestModel(IOrmModel Neutral, IReadOnlyDictionary<object, string> Names) : IOrmModel
{
    public IReadOnlyList<IOrmType> Types => Neutral.Types;

    public IReadOnlyList<IOrmEntityType> Entities => Neutral.Entities;

    public IReadOnlyList<IOrmEntityNavigation> Relationships => Neutral.Relationships;

    public static TestModel Build(Action<TestModelBuilder> configure, bool storesDerivedWithBase = false)
    {
        TestModelBuilder builder = new(storesDerivedWithBase);
        configure(builder);
        return (TestModel)builder.Build();
    }

    public static IReadOnlyList<string> ReadProperties<TEntity>() where TEntity : class, IOrmEntity<TEntity>
    {
        var entity = new ValueSelector<TEntity>(new TestModelBuilder());
        return [.. entity.Values.Select(value => $"{value.Name}: {((IOrmScalarType)value.Type).StoredType.Name}{(value.IsRequired ? "" : "?")}")];
    }
}
