namespace Assimalign.Cohesion.Fabric;

/// <summary>Guides a platform package in contributing a typed block to a resource declaration.</summary>
public abstract class PlatformBlock : IPlatformBlock
{
    void IPlatformBlock.Declare(IResourceDeclarationContext context, BlockSite site)
        => OnDeclare(context, site);

    /// <summary>Applies the platform block at its site in the declaration.</summary>
    /// <param name="context">The context receiving the declaration.</param>
    /// <param name="site">The platform and location of the block.</param>
    protected virtual void OnDeclare(IResourceDeclarationContext context, BlockSite site)
    {
    }
}
