using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Exposes the same scoped operations to the host and a credential-bound caller.
/// </summary>
public interface IResourceManagerOperations
{
    /// <summary>
    /// Replaces a scope's deployment and advances its revision.
    /// </summary>
    /// <param name="model">The entire model for the scope.</param>
    /// <param name="expectedRevision">The revision to match, or null to accept any revision.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The new revision and diagnostics, or a manager error.</returns>
    ValueTask<ResourceManagerResult<ResourceDeployResult>> DeployAsync(ResourceModel model, long? expectedRevision = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the scope and returns its last deployed revision.
    /// </summary>
    /// <param name="scope">The tenant or application deployment.</param>
    /// <param name="expectedRevision">The revision to match, or null to accept any revision.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The removed revision and diagnostics, or a manager error.</returns>
    ValueTask<ResourceManagerResult<ResourceDeployResult>> DeleteAsync(ResourceScope scope, long? expectedRevision = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one deployment's summaries in apply order.
    /// </summary>
    /// <param name="scope">The tenant or application deployment.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The current summaries and revision, or a manager error.</returns>
    ValueTask<ResourceManagerResult<ResourceScopeResult>> GetScopeAsync(ResourceScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the deployments visible to the caller.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The scopes readable by this caller, or a manager error.</returns>
    ValueTask<ResourceManagerResult<IReadOnlyList<ResourceScopeSummary>>> ListScopesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a detached resource and its current deployment revision.
    /// </summary>
    /// <param name="address">The scoped resource address.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A detached resource and revision, or a manager error.</returns>
    ValueTask<ResourceManagerResult<ResourceReadResult>> GetResourceAsync(ResourceAddress address, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a patch and admits the resulting model.
    /// </summary>
    /// <param name="request">The address, revision and replacements.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The committed revision and diagnostics, or a manager error.</returns>
    ValueTask<ResourceManagerResult<ResourceChangeResult>> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs an action and returns the resource at its resulting revision.
    /// </summary>
    /// <param name="address">The scoped resource address.</param>
    /// <param name="action">The registered action name.</param>
    /// <param name="input">The action input.</param>
    /// <param name="expectedRevision">The revision to match, or null to accept any revision.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The resulting resource and revision, or a manager error.</returns>
    ValueTask<ResourceManagerResult<ResourceReadResult>> InvokeActionAsync(ResourceAddress address, ResourceName action, JsonElement input,
        long? expectedRevision = null, CancellationToken cancellationToken = default);
}
