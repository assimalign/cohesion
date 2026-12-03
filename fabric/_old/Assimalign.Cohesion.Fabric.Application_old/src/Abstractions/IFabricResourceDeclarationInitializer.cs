namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Supplies resource-type defaults and validates them in the selected declaration scope.
/// </summary>
public interface IFabricResourceDeclarationInitializer
{
    /// <summary>Applies the defaults before the declaration's own settings are validated.</summary>
    /// <param name="context">The context for the resource being declared.</param>
    /// <param name="runsPrivileged">Whether the scope supports elevated requirements.</param>
    void Configure(IFabricResourceDeclarationContext context, bool runsPrivileged);
}
