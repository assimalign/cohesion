using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a role that can be assigned at resource or application scope.
/// </summary>
public abstract class Role
{
    private protected Role(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the name of the role.
    /// </summary>
    public string Name { get; }

    internal abstract IReadOnlyList<string> Areas { get; }

    internal bool Covers(string area) => Areas.Count == 0 || Areas.Contains(area);
}
