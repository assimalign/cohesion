namespace Assimalign.Cohesion.Fabric;

/// <summary>Guides a platform package in contributing typed options to a resource declaration.</summary>
public abstract class PlatformOptions : IFabricPlatformOptions
{
    void IFabricPlatformOptions.Declare(IFabricResourceDeclarationContext context, PlatformOptionsContext site)
        => OnDeclare(context, site);

    /// <summary>Applies the options within the declaration.</summary>
    /// <param name="context">The context receiving the declaration.</param>
    /// <param name="site">The platform and location of the options.</param>
    protected virtual void OnDeclare(IFabricResourceDeclarationContext context, PlatformOptionsContext site)
    {
    }
}
