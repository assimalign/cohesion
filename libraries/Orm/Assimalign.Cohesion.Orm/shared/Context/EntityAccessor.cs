using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Creates, reads and changes the entities of a class that is known only at run time.
/// </summary>
internal abstract class EntityAccessor
{
    protected EntityAccessor(Type type, IReadOnlyList<OrmEntityMember> members)
    {
        Type = type;
        Members = members;
        Values = [.. members.Where(member => member.StoredType is not null)];
    }

    public Type Type { get; }

    /// <summary>
    /// Gets the stored values and the value objects with several stored values.
    /// </summary>
    public IReadOnlyList<OrmEntityMember> Members { get; }

    /// <summary>
    /// Gets the stored values in the order of their indexes.
    /// </summary>
    public IReadOnlyList<OrmEntityMember> Values { get; }

    public abstract object Create(ReadOnlySpan<object?> values);

    public abstract void GetValues(object entity, Span<object?> values);

    public abstract bool HasValue(object entity, int index);

    public abstract void SetValue(object entity, int index, object? value);

    public abstract object? GetNavigation(object entity, int index);

    public abstract void SetNavigation(object entity, int index, object? value);

    public abstract IList CreateList();
}
