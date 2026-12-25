using System;
using System.Collections;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Calls the members that the build generated for an entity class.
/// </summary>
/// <typeparam name="TEntity">The entity class.</typeparam>
internal sealed class EntityAccessor<TEntity> : EntityAccessor
    where TEntity : class, IOrmEntity<TEntity>
{
    public EntityAccessor()
        : base(typeof(TEntity), TEntity.Members)
    {
    }

    public override object Create(ReadOnlySpan<object?> values) => TEntity.Create(values);

    public override void GetValues(object entity, Span<object?> values) => TEntity.GetValues((TEntity)entity, values);

    public override bool HasValue(object entity, int index) => TEntity.HasValue((TEntity)entity, index);

    public override void SetValue(object entity, int index, object? value) => TEntity.SetValue((TEntity)entity, index, value);

    public override object? GetNavigation(object entity, int index) => TEntity.GetNavigation((TEntity)entity, index);

    public override void SetNavigation(object entity, int index, object? value) => TEntity.SetNavigation((TEntity)entity, index, value);

    public override IList CreateList() => new List<TEntity>();
}
