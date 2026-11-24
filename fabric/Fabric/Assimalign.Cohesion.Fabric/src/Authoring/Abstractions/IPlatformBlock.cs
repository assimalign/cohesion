using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Defines how a platform package contributes a typed block to a resource declaration.
/// </summary>
public interface IPlatformBlock
{
    /// <summary>
    /// Applies the platform block at its site in the declaration.
    /// </summary>
    /// <param name="context">The context receiving the declaration.</param>
    /// <param name="site">The platform and location of the block.</param>
    /// <remarks>For platform packages that contribute blocks to declarations.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Declare(DeclarationContext context, BlockSite site);
}
