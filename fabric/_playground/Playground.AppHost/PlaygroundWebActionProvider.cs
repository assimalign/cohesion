using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Actions;
using Assimalign.Cohesion.Fabric.Actions.ResourceManager;
using Assimalign.Cohesion.Fabric.Web;

namespace Playground.AppHost;

internal sealed class PlaygroundWebActionProvider : IResourceActionProvider
{
    public ResourceCategory Category { get; } = new("Cohesion.Web", "App");

    public IReadOnlyList<ResourceActionDefinition> Actions { get; } = [WebResourceActions.SetCors];

    public ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Resource is not WebResource ||
            context.Request.Action != WebResourceActions.SetCors.Name ||
            context.Request.Input is not SetCorsRequest request)
        {
            throw new ArgumentException("The Web action provider requires a SetCors request for a Web resource.", nameof(context));
        }

        return ValueTask.FromResult(new ResourceActionResult([
            new ResourceSpecChange(WebResourceActions.CorsAllowedOriginsPath, request.AllowedOrigins),
        ]));
    }

    public IResource ApplySpecChanges(IResource resource, IReadOnlyList<ResourceSpecChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (resource is not WebResource web)
        {
            throw new ArgumentException("The Web action provider can only update Web resources.", nameof(resource));
        }
        if (changes is not [{ Path: WebResourceActions.CorsAllowedOriginsPath, Value: IReadOnlyList<string> origins }])
        {
            throw new ArgumentException("SetCors requires one replacement of the allowed origins.", nameof(changes));
        }

        var request = new SetCorsRequest(origins);
        var updated = new WebResource(web.Name, web.ProjectPath, web.AssemblyName, new WebResourceSettings
        {
            Cors = new WebResourceCorsSettings { AllowedOrigins = request.AllowedOrigins },
            UpstreamUrl = web.Settings.UpstreamUrl,
        });
        updated.Actions.AddRange(web.Actions);
        foreach (var binding in web.Bindings)
        {
            updated.Bind(binding);
        }
        return updated;
    }
}
