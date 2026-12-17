using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity;

/// <summary>
/// Operates identities, role definitions and role assignments on one identity system, and answers access checks against it.
/// </summary>
public abstract class IdentityProvider : IResourceManagerAccessProvider
{
    /// <summary>
    /// Initializes the provider.
    /// </summary>
    protected IdentityProvider()
    {
    }

    /// <summary>
    /// Converges the identity system toward an identity's desired state.
    /// </summary>
    /// <param name="identity">The identity.</param>
    /// <param name="context">What the reconcile observes.</param>
    /// <param name="cancellationToken">Cancels the reconcile.</param>
    /// <returns>The observation.</returns>
    public abstract ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityResource identity, ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Converges the identity system toward a role definition's desired state.
    /// </summary>
    /// <param name="role">The role definition.</param>
    /// <param name="context">What the reconcile observes.</param>
    /// <param name="cancellationToken">Cancels the reconcile.</param>
    /// <returns>The observation.</returns>
    public abstract ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityRoleDefinitionResource role, ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Converges the identity system toward a role assignment's desired state.
    /// </summary>
    /// <param name="assignment">The role assignment.</param>
    /// <param name="context">What the reconcile observes.</param>
    /// <param name="cancellationToken">Cancels the reconcile.</param>
    /// <returns>The observation.</returns>
    public abstract ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityRoleAssignmentResource assignment, ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an identity, role definition or role assignment from the identity system.
    /// </summary>
    /// <param name="context">What the release observes. Its resource says which kind is removed.</param>
    /// <param name="cancellationToken">Cancels the removal.</param>
    /// <returns>Whether the resource is removed.</returns>
    public abstract ValueTask<bool> RemoveAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public abstract ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceScope scope,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public abstract ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource,
        CancellationToken cancellationToken = default);
}
