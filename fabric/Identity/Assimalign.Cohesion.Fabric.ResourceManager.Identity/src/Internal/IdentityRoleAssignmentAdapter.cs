using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Internal;

/// <summary>
/// Operates role assignments.
/// </summary>
internal sealed class IdentityRoleAssignmentAdapter : IdentityProviderAdapter<IdentityRoleAssignmentResource>
{
    public IdentityRoleAssignmentAdapter(IdentityProvider provider) : base(provider, ResourceCategory.IdentityRoleAssignment)
    {
    }

    protected override ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityRoleAssignmentResource resource, ProviderResourceOperationContext context,
        CancellationToken cancellationToken) => Provider.ApplyAsync(resource, context, cancellationToken);
}
