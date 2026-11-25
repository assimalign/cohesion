using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// Provides strongly typed implementation hooks for a fabric resource provider.
/// </summary>
public abstract class FabricResourceProvider : IFabricResourceProvider
{
    /// <inheritdoc cref="IFabricResourceProvider.Manifest"/>
    protected abstract ResourceProviderManifest Manifest { get; }

    /// <inheritdoc cref="IFabricResourceProvider.Validate"/>
    protected abstract FabricDiagnostics Validate(ResourceView resource, ResourceValidationContext context);

    /// <inheritdoc cref="IFabricResourceProvider.Plan"/>
    protected abstract ResourcePlan Plan(ResourceView resource, FabricEnvironment environment);

    /// <inheritdoc cref="IFabricResourceProvider.ReconcileAsync"/>
    protected abstract ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken);

    /// <inheritdoc cref="IFabricResourceProvider.ReleaseAsync"/>
    protected abstract ValueTask<ResourceReleaseResult> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken);

    /// <inheritdoc cref="IFabricResourceProvider.InvokeActionAsync"/>
    protected abstract ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken);

    ResourceProviderManifest IFabricResourceProvider.Manifest => Manifest;

    FabricDiagnostics IFabricResourceProvider.Validate(ResourceView resource, ResourceValidationContext context)
        => Validate(resource, context);

    ResourcePlan IFabricResourceProvider.Plan(ResourceView resource, FabricEnvironment environment)
        => Plan(resource, environment);

    ValueTask<ResourceReconcileResult> IFabricResourceProvider.ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken)
        => ReconcileAsync(context, cancellationToken);

    ValueTask<ResourceReleaseResult> IFabricResourceProvider.ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken)
        => ReleaseAsync(context, cancellationToken);

    ValueTask<ResourceActionResult> IFabricResourceProvider.InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken)
        => InvokeActionAsync(context, cancellationToken);
}
