using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Internal;

/// <summary>
/// Operates identities.
/// </summary>
internal sealed class IdentityResourceAdapter : IdentityProviderAdapter<IdentityResource>
{
    public IdentityResourceAdapter(IdentityProvider provider) : base(provider, ResourceCategory.Identity)
    {
    }

    protected override ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityResource resource, ProviderResourceOperationContext context,
        CancellationToken cancellationToken) => Provider.ApplyAsync(resource, context, cancellationToken);
}
