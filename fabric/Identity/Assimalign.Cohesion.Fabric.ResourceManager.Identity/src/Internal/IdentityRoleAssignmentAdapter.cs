using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Internal;

/// <summary>
/// Operates role assignments.
/// </summary>
internal sealed class IdentityRoleAssignmentAdapter : IdentityProviderAdapter<IdentityRoleAssignmentResource>
{
    public IdentityRoleAssignmentAdapter(IdentityProvider provider) : base(provider, ResourceCategory.IdentityRoleAssignment)
    {
    }

    protected override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityRoleAssignmentResource resource, ResourceOperationContext context,
        CancellationToken cancellationToken) => Provider.ApplyAsync(resource, context, cancellationToken);
}
