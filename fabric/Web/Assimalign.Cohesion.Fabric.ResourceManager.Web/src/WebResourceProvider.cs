using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Web;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Web;

/// <summary>
/// Runs a Web resource as a child program workload in the same scope and with the Web resource's attached identity.
/// Publishes the workload's URL as the Web resource's own.
/// </summary>
public sealed class WebResourceProvider : IResourceManagerProvider
{
    private const string urlOutput = "url";

    /// <inheritdoc />
    public ResourceCategory Category => ResourceCategory.WebApp;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource"/> is not a <see cref="WebResource"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The Web resource needs a program project path or an image. A deployment reports that first, as the diagnostic
    /// <c>WebProjectPathMissing</c> of the resource's definition, so this reaches only a caller that plans a
    /// resource it has not validated.
    /// </exception>
    public Task<ProviderResourcePlan> PlanAsync(Resource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource is not WebResource web)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WebResourceRequired, resource.Id),
                nameof(resource));
        }
        cancellationToken.ThrowIfCancellationRequested();

        var program = web.Properties?.Program;
        if (program is null || (string.IsNullOrWhiteSpace(program.ProjectPath) && string.IsNullOrWhiteSpace(program.Image)))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WebProjectPathMissing, web.Id));
        }

        var workload = new WorkloadResource(web.Name);
        workload.Properties!.Program = program with { };
        workload.Properties.Ports.Add(new WorkloadPort("http", 8080));
        workload.Properties.Identity = web.TryGetIdentity(out var identity) ? identity.Id : (ResourceId?)null;
        return Task.FromResult(new ProviderResourcePlan { Children = [workload] });
    }

    /// <inheritdoc />
    public ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in context.Plan.Children)
        {
            var reference = new ResourceOutputReference(new ResourceAddress(context.Address.Scope, child.Id), urlOutput);
            if (context.Outputs.TryGetValue(reference, out var url))
            {
                outputs[urlOutput] = url;
                break;
            }
        }
        return ValueTask.FromResult(new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Ready, Outputs = outputs });
    }

    /// <inheritdoc />
    public ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(true);
    }
}
