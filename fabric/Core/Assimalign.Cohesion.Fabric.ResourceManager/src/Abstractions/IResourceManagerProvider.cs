using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

public interface IResourceManagerProvider
{
    /// <summary>
    /// 
    /// </summary>
    IResourceDefinition Definition { get; }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="state"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<ResourcePlan> PlanAsync(ResourceDesiredState state, CancellationToken cancellationToken = default);

    /// <summary>
    /// Converges the platform toward the resource's spec and reports what it observed.
    /// </summary>
    /// <param name="context">What the reconcile observes.</param>
    /// <param name="cancellationToken">A token that cancels the reconcile.</param>
    /// <returns>The observation.</returns>
    ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases what the resource owns before it is deleted.
    /// </summary>
    /// <param name="context">What the release observes.</param>
    /// <param name="cancellationToken">A token that cancels the release.</param>
    /// <returns>Whether the resource is released.</returns>
    ValueTask<ResourceReleaseResult> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one of the provider's declared actions.
    /// </summary>
    /// <param name="context">The invocation.</param>
    /// <param name="cancellationToken">A token that cancels the action.</param>
    /// <returns>The outcome.</returns>
    ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default);
}
