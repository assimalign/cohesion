using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Internal;

/// <summary>
/// Operates role definitions.
/// </summary>
internal sealed class IdentityRoleDefinitionAdapter : IdentityProviderAdapter<IdentityRoleDefinitionResource>
{
    public IdentityRoleDefinitionAdapter(IdentityProvider provider) : base(provider, ResourceCategory.IdentityRoleDefinition)
    {
    }

    protected override ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityRoleDefinitionResource resource, ProviderResourceOperationContext context,
        CancellationToken cancellationToken) => Provider.ApplyAsync(resource, context, cancellationToken);
}
