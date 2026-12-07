using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Identity.ResourceManager.Internal;

/// <summary>
/// Operates role definitions.
/// </summary>
internal sealed class IdentityRoleDefinitionAdapter : IdentityProviderAdapter<IdentityRoleDefinitionResource>
{
    public IdentityRoleDefinitionAdapter(IdentityProvider provider) : base(provider, ResourceCategory.IdentityRoleDefinition)
    {
    }

    protected override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityRoleDefinitionResource resource, ResourceOperationContext context,
        CancellationToken cancellationToken) => Provider.ApplyAsync(resource, context, cancellationToken);
}
