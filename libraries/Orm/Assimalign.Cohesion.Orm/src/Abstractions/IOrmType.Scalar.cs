using System;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a type stored as one value.
/// </summary>
public interface IOrmScalarType : IOrmType
{
    /// <summary>
    /// Gets the type of the stored value. For a <c>UserId</c> wrapping a <see cref="Guid"/> this is
    /// <see cref="Guid"/>. For an unwrapped value, including an enum, it is the type itself.
    /// </summary>
    Type StoredType { get; }
}
