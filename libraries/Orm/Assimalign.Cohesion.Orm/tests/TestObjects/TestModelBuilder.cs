using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Tests;

internal sealed class TestModelBuilder : OrmModelBuilder
{
    private readonly bool _storesDerivedWithBase;

    public TestModelBuilder(bool storesDerivedWithBase = false)
        : base(storesDerivedWithBase)
    {
        _storesDerivedWithBase = storesDerivedWithBase;
    }

    public OrmEntityBuilder<TEntity, Action<string, Type?>> Entity<TEntity>(Action<OrmEntityBuilder<TEntity, Action<string, Type?>>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => Entity(null, configure);

    public OrmEntityBuilder<TEntity, Action<string, Type?>> Entity<TEntity>(string? name, Action<OrmEntityBuilder<TEntity, Action<string, Type?>>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
    {
        OrmEntityBuilder<TEntity, Action<string, Type?>> entity = new(this, name, (_, setName) => setName);
        configure?.Invoke(entity);
        return entity;
    }

    public List<(IOrmEntity Entity, IReadOnlyList<IOrmEntityMember> Declared)> Keys { get; } = [];

    /// <summary>
    /// Exposes the database naming convention for tests of inherited names.
    /// </summary>
    /// <param name="entity">The entity whose place is being named.</param>
    /// <param name="convention">The default naming rule.</param>
    /// <returns>The name of the entity's place.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public string Name(IOrmEntity entity, Func<string, string> convention) => GetName(entity, convention);

    public string? Name(IOrmEntityMember member) => GetName(member);

    protected override IReadOnlyList<IOrmEntityMember> GetKey(IOrmEntity entity, IReadOnlyList<IOrmEntityMember> declared)
    {
        Keys.Add((entity, declared));
        return base.GetKey(entity, declared);
    }

    protected override IOrmModel CreateModel(IOrmModel model)
    {
        Dictionary<object, string> names = [];
        foreach (IOrmEntity entity in model.Entities)
        {
            names.Add(entity, GetName(entity, name => $"by convention: {name}"));
            foreach (IOrmEntityMember value in entity.Values)
            {
                names.TryAdd(value, GetName(value) ?? $"by convention: {value.Name}");
            }

            EnsureUniqueNames(entity, entity.Values, value => names[value], StringComparer.Ordinal);
        }

        foreach (var place in model.Entities.Where(_ => !_storesDerivedWithBase).GroupBy(entity => names[entity]))
        {
            EnsureOneEntity(place.Key, place);
        }

        foreach (IOrmEntityNavigation relationship in model.Relationships)
        {
            names.Add(relationship, GetName(relationship) ?? $"by convention: {names[relationship.Source]}, {names[relationship.Target]}");
            names.Add(relationship.Inverse, GetName(relationship.Inverse) ?? $"by convention: {names[relationship.Source]}, {names[relationship.Target]}");
        }

        return new TestModel(model, names);
    }
}
