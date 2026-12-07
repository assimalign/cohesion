using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Identity.ResourceManager.Internal;

/// <summary>
/// Operates one identity category through an identity provider: an empty plan, a typed apply, and a removal.
/// </summary>
/// <typeparam name="TResource">The resource type of the category.</typeparam>
internal abstract class IdentityProviderAdapter<TResource> : IResourceManagerProvider
    where TResource : class, IResource
{
    protected IdentityProviderAdapter(IdentityProvider provider, ResourceCategory category)
    {
        Provider = provider;
        Category = category;
    }

    public ResourceCategory Category { get; }

    protected IdentityProvider Provider { get; }

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        Require(resource);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ResourcePlan());
    }

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ApplyAsync(Require(context.Resource), context, cancellationToken);
    }

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Provider.RemoveAsync(context, cancellationToken);
    }

    protected abstract ValueTask<ResourceReconcileResult> ApplyAsync(TResource resource, ResourceOperationContext context,
        CancellationToken cancellationToken);

    private static TResource Require(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource as TResource ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
            IdentityProviderErrorMessages.ResourceTypeMismatch, resource.Id, typeof(TResource).Name), nameof(resource));
    }
}
