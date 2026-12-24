using System;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Describes one stored value of an entity. Each database adds where it is.
/// </summary>
/// <param name="Entity">The class of the entity.</param>
/// <param name="Path">The path of the property, or the name of the relationship for a foreign key without a property.</param>
/// <param name="Mapping">The conversion of the property, or of the key it refers to.</param>
/// <param name="IsRequired">Whether every stored entity has a value.</param>
internal sealed partial record EntitySlot(Type Entity, string Path, ValueMapping Mapping, bool IsRequired)
{
    /// <summary>
    /// Gets the relationship that this value is the foreign key of.
    /// </summary>
    public IOrmEntityNavigation? Reference { get; init; }

    /// <summary>
    /// Gets where the value is stored, for an error message.
    /// </summary>
    public partial string Place { get; }

    public override string ToString() => $"{Entity.Name}.{Path}";
}
