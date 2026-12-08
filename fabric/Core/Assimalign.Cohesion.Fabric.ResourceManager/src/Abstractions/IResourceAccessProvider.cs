using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Decides whether the holder of a credential has a permission on an application or a resource.
/// </summary>
public interface IResourceAccessProvider
{
    /// <summary>
    /// Checks whether the credential's holder has a permission on an application.
    /// </summary>
    /// <param name="credential">The caller's credential.</param>
    /// <param name="permission">The permission, in the form <c>{namespace}/{type}/{operation}</c>.</param>
    /// <param name="application">The application the permission applies to.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the permission is granted.</returns>
    ValueTask<bool> CheckAccessAsync(string credential, string permission, ApplicationId application,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether the credential's holder has a permission on a resource.
    /// </summary>
    /// <param name="credential">The caller's credential.</param>
    /// <param name="permission">The permission, in the form <c>{namespace}/{type}/{operation}</c>.</param>
    /// <param name="resource">The resource the permission applies to.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the permission is granted.</returns>
    ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource,
        CancellationToken cancellationToken = default);
}
