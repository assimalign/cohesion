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
/// A collection of stored values is an array of their stored type.
/// </param>
/// <param name="IsRequired">
/// Whether the member itself is required, independently of any containing value object.
/// A single-value wrapper is required only when every step inside it is required.
/// </param>
public readonly record struct OrmEntityMember(string Path, Type Type, Type? StoredType, bool IsRequired)
{
    /// <summary>
    /// Gets the path from a wrapper to the value it holds, such as <c>Value</c> for a <c>UserId</c> that wraps a
    /// <see cref="Guid"/>. It is <see langword="null"/> for any other member.
    /// </summary>
    public string? StoredPath { get; init; }

    /// <summary>
    /// Gets the conversion from a value of <see cref="Type"/> to its stored value. It is <see langword="null"/>
    /// when the value is stored as it is, and for a value object with several stored values.
    /// </summary>
    public Func<object, object?>? ToStored { get; init; }

    /// <summary>
    /// Gets the conversion from a stored value to a value of <see cref="Type"/>. A value object with several
    /// stored values takes all of them as an <c>object[]</c>. It is <see langword="null"/> when the value is
    /// stored as it is.
    /// </summary>
    public Func<object?, object?>? FromStored { get; init; }
}
