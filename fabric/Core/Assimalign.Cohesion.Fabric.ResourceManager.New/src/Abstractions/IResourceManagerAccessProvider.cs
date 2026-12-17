using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Decides whether the holder of a credential has a permission on a scope or a resource.
/// </summary>
public interface IResourceManagerAccessProvider
{
    /// <summary>
    /// Checks whether the credential's holder has a permission on a scope.
    /// </summary>
    /// <param name="credential">The caller's credential.</param>
    /// <param name="permission">The permission, in the form <c>{namespace}/{type}/{operation}</c>.</param>
    /// <param name="scope">The scope the permission applies to.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the permission is granted.</returns>
    ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceScope scope,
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
