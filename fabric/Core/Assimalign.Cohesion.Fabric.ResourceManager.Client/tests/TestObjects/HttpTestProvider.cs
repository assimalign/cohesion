using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

internal sealed class HttpTestProvider : IResourceManagerProvider, IResourceActionProvider
{
    internal HttpTestProvider(ResourceCategory category)
    {
        Category = category;
    }

    public ResourceCategory Category { get; }

    public IReadOnlyList<ResourceActionDefinition> Actions { get; } =
        [new ResourceActionDefinition("echo", typeof(string)), new ResourceActionDefinition("structured", typeof(object))];

    internal Func<ResourceActionResult>? ActionResult { get; init; }

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
        => Task.FromResult(new ResourcePlan());

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ResourceReconcileResult
        {
            State = ResourceReconcileState.Ready,
            Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, "TestWarning", "Applied with a warning.")]
        });

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    public ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(ActionResult?.Invoke() ?? new ResourceActionResult(context.Request.Input));
}
