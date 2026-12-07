using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Identity.ResourceManager.Internal;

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
