using System;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.Web;

namespace Playground.AppHost;

internal static class PlaygroundKubernetesExtensions
{
    extension(IResourceModelBuilder builder)
    {
        public PlaygroundKubernetesSection Kubernetes => new(builder);
    }
}

internal sealed class PlaygroundKubernetesSection(IResourceModelBuilder builder)
{
    public IResourceModelBuilder AddGateway(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return builder.AddResource(_ => new PlaygroundGateway(name));
    }

    public IResourceModelBuilder AddHttpRoute(ResourceName name, ResourceName gatewayName, ResourceName webName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(webName);
        return builder.AddResource(context =>
        {
            var gateway = context.Require<PlaygroundGateway>(PlaygroundGateway.GetId(gatewayName));
            var web = context.Require<WebResource>(WebResource.GetId(webName));
            return new PlaygroundHttpRoute(name, gateway, web);
        });
    }
}

internal abstract class PlaygroundKubernetesResource(ResourceName name, ResourceCategory category) : Resource(name, category), IPlatformResource
{
    public PlatformName Platform => "kubernetes";

    protected static ResourceId GetResourceId(ResourceCategory category, ResourceName name)
        => new(name, category);
}

internal sealed class PlaygroundGateway(ResourceName name) : PlaygroundKubernetesResource(name, _category)
{
    private static readonly ResourceCategory _category = new("Kubernetes.GatewayApi", "Gateway");

    public static ResourceId GetId(ResourceName name) => GetResourceId(_category, name);
}

internal sealed class PlaygroundHttpRoute(ResourceName name, PlaygroundGateway gateway, WebResource web)
    : PlaygroundKubernetesResource(name, _category)
{
    private static readonly ResourceCategory _category = new("Kubernetes.GatewayApi", "HTTPRoute");

    public ResourceId Gateway { get; } = gateway.Id;

    public ResourceId Backend { get; } = web.Id;
}
