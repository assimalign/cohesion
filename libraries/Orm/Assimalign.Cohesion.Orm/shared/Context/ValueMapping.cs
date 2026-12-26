using System;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Converts the values of a property or of an expression to values that the database stores, and back.
/// </summary>
/// <param name="Type">The type in the code, such as <c>UserId</c>, without the <see cref="Nullable{T}"/> wrapper.</param>
/// <param name="Stored">The type in the database, such as the <see cref="Guid"/> in a <c>UserId</c>.</param>
internal sealed partial record ValueMapping(Type Type, StoredType Stored)
{
    /// <summary>
    /// Gets the path from the value to the stored value, such as <c>Value</c>, or <see langword="null"/> when the value is stored as it is.
    /// </summary>
    public string? StoredPath { get; init; }

    public Func<object, object?>? ToStored { get; init; }

    public Func<object?, object?>? FromStored { get; init; }

    public static ValueMapping Create(OrmEntityMember member, StoredType stored) => new(member.Type, stored)
    {
        StoredPath = member.StoredPath,
        ToStored = member.ToStored,
        FromStored = member.FromStored
    };
}
