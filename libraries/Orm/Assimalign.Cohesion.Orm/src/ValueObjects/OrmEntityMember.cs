using System;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes one stored value or value object in the generated list of an entity's members.
/// A wrapper around a single value occupies one row with its own type and the inner stored type.
/// </summary>
/// <param name="Path">The property path from the entity, such as <c>Info.Surname</c>.</param>
/// <param name="Type">The declared type without nullable annotations or the <see cref="Nullable{T}"/> wrapper.</param>
/// <param name="StoredType">
/// The type of the stored value, or <see langword="null"/> for a value object with several stored values.
/// </param>
/// <param name="IsRequired">
/// Whether the member itself is required, independently of any containing value object.
/// A single-value wrapper is required only when every step inside it is required.
/// </param>
public readonly record struct OrmEntityMember(string Path, Type Type, Type? StoredType, bool IsRequired);
