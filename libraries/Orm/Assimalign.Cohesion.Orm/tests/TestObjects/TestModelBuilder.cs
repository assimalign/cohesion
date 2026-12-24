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

    public List<IOrmModel> ModelsDuringBuild { get; } = [];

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

    public List<(IOrmEntityType Entity, IReadOnlyList<IOrmTypeMember> Declared)> Keys { get; } = [];

    /// <summary>
    /// Exposes the database naming convention for tests of inherited names.
    /// </summary>
    /// <param name="entity">The entity whose place is being named.</param>
    /// <param name="convention">The default naming rule.</param>
    /// <returns>The name of the entity's place.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public string Name(IOrmEntityType entity, Func<string, string> convention) => GetName(entity, convention);

    public string? Name(IOrmTypeMember member) => GetName(member);

    protected override IReadOnlyList<IOrmTypeMember> GetKey(IOrmEntityType entity, IReadOnlyList<IOrmTypeMember> declared)
    {
        Keys.Add((entity, declared));
        return base.GetKey(entity, declared);
    }

    protected override IOrmModel CreateModel(IOrmModel model)
    {
        ModelsDuringBuild.AddRange(model.Types.Select(type => type.Model));
        Dictionary<object, string> names = [];
        foreach (IOrmEntityType entity in model.Entities)
        {
            names.Add(entity, GetName(entity, name => $"by convention: {name}"));
            foreach (IOrmTypeMember value in entity.Values)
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
