using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Supplies resource-type defaults and validates them in the selected declaration scope.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IResourceDeclarationInitializer
{
    /// <summary>Applies the defaults before the declaration's own settings are validated.</summary>
    /// <param name="context">The context for the resource being declared.</param>
    /// <param name="runsPrivileged">Whether the scope supports elevated requirements.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Configure(IResourceDeclarationContext context, bool runsPrivileged);
}
