using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a value object or an entity.
/// </summary>
public interface IOrmComplexType : IOrmType
{
    /// <summary>
    /// Gets the direct members in class order. Relationships appear separately in
    /// <see cref="IOrmEntityType.Navigations"/>.
    /// </summary>
    IReadOnlyList<IOrmTypeMember> Members { get; }
}
