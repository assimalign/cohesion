using System;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a type in a database model.
/// </summary>
public interface IOrmType
{
    /// <summary>
    /// Gets the runtime type without the <see cref="Nullable{T}"/> wrapper.
    /// </summary>
    Type Type { get; }

    /// <summary>
    /// Gets the model to which this type belongs.
    /// </summary>
    IOrmModel Model { get; }
}
