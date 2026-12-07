using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Actions;
using Assimalign.Cohesion.Fabric.Actions.ResourceManager;
using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.Web;

namespace Playground.AppHost;

internal sealed class ResourceManagerRunner : IApplicationRunner
{
    private readonly bool _withKubernetesRoute;
    private readonly bool _withCorsAction;

    internal ResourceManagerRunner(bool withKubernetesRoute, bool withCorsAction)
    {
        _withKubernetesRoute = withKubernetesRoute;
        _withCorsAction = withCorsAction;
    }

    public async Task RunAsync(ResourceModel manifest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = _withKubernetesRoute ? manifest.SelectPlatform("kubernetes") : manifest;
        var plan = ResourceManagerManifest.Create(selected);
        var publication = _withCorsAction
            ? ApplicationActionManifest.Create(selected)
            : null;

        Console.WriteLine("Manifest resources:");
        foreach (var entry in manifest.Definitions)
        {
            var resource = entry.Resource;
            Console.WriteLine($"  {resource.Id}");
            if (resource is IPlatformResource platformResource)
            {
                Console.WriteLine($"    Platform: {platformResource.Platform}");
            }
            if (entry.DependsOn.Count > 0)
            {
                Console.WriteLine($"    Requires: {string.Join(", ", entry.DependsOn)}");
            }
            switch (resource)
            {
                case IdentityRoleAssignmentResource assignment:
                    Console.WriteLine($"    Assigned identity: {assignment.Properties.IdentityId}");
                    Console.WriteLine($"    Role: {assignment.Properties.RoleId}");
                    Console.WriteLine($"    Scope: {assignment.Properties.ScopeId}");
                    break;
                case IdentityResource identity:
                    Console.WriteLine($"    Identity ID: {identity.Properties.IdentityId}");
                    break;
            }
            if (publication is not null && publication.Actions.TryGetValue(resource.Id, out var actions))
            {
                foreach (var action in actions)
                {
                    Console.WriteLine($"    Exposed action: {action.Name}");
                }
            }
            if (resource.Properties is ProgramResourceProperties program)
            {
                Console.WriteLine($"    Project: {program.Program.ProjectPath}");
                Console.WriteLine($"    Assembly: {program.Program.AssemblyName}");
            }
            if (resource is WebResource web)
            {
                Console.WriteLine($"    Web origins: {string.Join(", ", web.Properties.Cors.AllowedOrigins)}");
                switch (web.Properties.UpstreamUrl)
                {
                    case ResourceValue<Uri>.Literal literal:
                        Console.WriteLine($"    Upstream URL (literal): {literal.Value}");
                        break;
                    case ResourceValue<Uri>.Output output:
                        var reference = output.Reference;
                        Console.WriteLine($"    Upstream URL (output): {reference.Tenant}/{reference.Application}/{reference.Resource}#{reference.OutputName}");
                        break;
                }
            }
        }

        PrintApplyOrder(_withKubernetesRoute ? "Kubernetes apply order:" : "Apply order:", plan);
        if (_withKubernetesRoute)
        {
            PrintApplyOrder("Docker apply order:", ResourceManagerManifest.Create(manifest.SelectPlatform("docker")));
        }
        if (publication is not null)
        {
            await ShowCorsActionAsync(publication, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void PrintApplyOrder(string label, ResourceManagerManifest plan)
    {
        Console.WriteLine(label);
        foreach (var resource in plan.ApplyOrder)
        {
            Console.WriteLine($"  {resource.Id}");
        }
    }

    private static async Task ShowCorsActionAsync(ApplicationActionManifest publication,
        CancellationToken cancellationToken)
    {
        var manifest = publication.Manifest;
        var resource = ResourceId.GetWebAppId("storefront");
        var address = new ResourceAddress(manifest.Application, resource);
        var deployment = ResourceManagerApplication.Create([], static _ => false,
            request => request.Resource.Equals(address));
        var revision = deployment.Deploy(ApplicationActionManifest.Create(manifest));
        var cors = new WebCorsProperties();
        cors.AllowedOrigins.Add("https://override.example.test");
        var request = new ResourceChangeRequest(address, revision, [new ResourcePropertyChange("cors", cors)]);

        var validation = await deployment.ChangeAsync(request, cancellationToken).ConfigureAwait(false);
        foreach (var diagnostic in validation.Diagnostics)
        {
            Console.WriteLine($"  {diagnostic.Severity} {diagnostic.Code} {diagnostic.Path}: {diagnostic.Message}");
        }
        var changed = (WebResource)deployment.GetResource(resource);
        Console.WriteLine($"Web origins after change: {string.Join(", ", changed.Properties.Cors.AllowedOrigins)}");

        deployment.Deploy(ApplicationActionManifest.Create(manifest));
        var redeployed = (WebResource)deployment.GetResource(resource);
        Console.WriteLine($"Web origins after redeploy: {string.Join(", ", redeployed.Properties.Cors.AllowedOrigins)}");
    }
}
