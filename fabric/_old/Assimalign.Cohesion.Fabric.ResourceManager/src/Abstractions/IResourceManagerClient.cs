using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Deploys resource models and reads, changes and acts on deployed resources.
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
    /// Lists deployed applications visible to the caller in first successful deployment order.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The application IDs and current revisions.</returns>
    ValueTask<IReadOnlyList<ResourceApplicationSummary>> GetApplicationsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a deployed application's revision and its resources in apply order.
    /// </summary>
    /// <param name="application">The deployed application.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The application and its resource summaries.</returns>
    ValueTask<ResourceApplicationResult> GetApplicationAsync(ApplicationId application, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the current desired state of a deployed resource.
    /// </summary>
    /// <param name="resource">The resource's address.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The resource and the application's current revision.</returns>
    ValueTask<ResourceReadResult> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces properties of one deployed resource, then plans and reconciles it.
    /// </summary>
    /// <param name="request">The resource, the revision the caller read, and the properties to replace.</param>
    /// <param name="cancellationToken">Cancels the change.</param>
    /// <returns>
    /// The revision and diagnostics. An error leaves the stored state and revision unchanged.
    /// An error from validating or planning the change means no provider reconciled anything. An
    /// error from reconciling means a provider may already have applied part of the change to the platform.
    /// </returns>
    ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Invokes an action registered for a deployed resource's category.
    /// </summary>
    /// <param name="request">The resource, the revision the caller read, the action and its input.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The action output or its reported error.</returns>
    ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceActionRequest request,
        CancellationToken cancellationToken = default);
}
