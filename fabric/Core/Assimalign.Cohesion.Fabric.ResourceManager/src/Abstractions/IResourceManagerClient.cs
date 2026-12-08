using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Deploys resource models to a resource manager and changes the resources it holds.
/// </summary>
public interface IResourceManagerClient
{
    /// <summary>
    /// Validates, plans and applies an application's resource model, and releases the resources it no longer declares.
    /// </summary>
    /// <param name="model">The application's resource model.</param>
    /// <param name="cancellationToken">Cancels the deploy.</param>
    /// <returns>The revision and the diagnostics.</returns>
    ValueTask<ResourceDeployResult> DeployAsync(ResourceModel model, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the current desired state of a deployed resource.
    /// </summary>
    /// <param name="resource">The resource's address.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The resource.</returns>
    ValueTask<IResource> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces properties of one deployed resource, then plans and reconciles it.
    /// </summary>
    /// <param name="request">The resource, the revision the caller read, and the properties to replace.</param>
    /// <param name="cancellationToken">Cancels the change.</param>
    /// <returns>
    /// The validation outcome. When it has an error, the resource manager stored nothing and still holds the
    /// state it had. An error from validating or planning the change means no provider reconciled anything. An
    /// error from reconciling means a provider may already have applied part of the change to the platform.
    /// </returns>
    ValueTask<ResourceValidationContext> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Invokes an action that a deployed resource's provider declares.
    /// </summary>
    /// <param name="request">The resource, the revision the caller read, the action and its input.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The action's result.</returns>
    ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionRequest request, CancellationToken cancellationToken = default);
}
