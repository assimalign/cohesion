using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Defines how a platform package contributes typed options to a resource declaration.
/// </summary>
public interface IPlatformOptions
{
    /// <summary>
    /// Applies the options within the declaration.
    /// </summary>
    /// <param name="context">The context receiving the declaration.</param>
    /// <param name="site">The platform and location of the options.</param>
    /// <remarks>For platform packages that contribute options to declarations.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Declare(IResourceDeclarationContext context, PlatformOptionsContext site);
}
