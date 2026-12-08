using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Internal;

/// <summary>
/// Operates identities.
/// </summary>
internal sealed class IdentityResourceAdapter : IdentityProviderAdapter<IdentityResource>
{
    public IdentityResourceAdapter(IdentityProvider provider) : base(provider, ResourceCategory.Identity)
    {
    }

    protected override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityResource resource, ResourceOperationContext context,
        CancellationToken cancellationToken) => Provider.ApplyAsync(resource, context, cancellationToken);
}
