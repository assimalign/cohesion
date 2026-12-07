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

internal sealed class PlaygroundKubernetesSection
{
    private readonly IResourceModelBuilder _builder;

    internal PlaygroundKubernetesSection(IResourceModelBuilder builder)
    {
        _builder = builder;
    }

    public IResourceModelBuilder AddGateway(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        return _builder.AddResource(_ => new PlaygroundGateway(name));
    }

    public IResourceModelBuilder AddHttpRoute(ResourceName name, ResourceName gatewayName, ResourceName webName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayName.Value, nameof(gatewayName));
        ArgumentException.ThrowIfNullOrWhiteSpace(webName.Value, nameof(webName));
        return _builder.AddResource(context =>
        {
            var gateway = context.Require<PlaygroundGateway>(PlaygroundGateway.GetId(gatewayName));
            var web = context.Require<WebResource>(ResourceId.GetWebAppId(webName));
            return new PlaygroundHttpRoute(name, gateway, web);
        });
    }
}

internal abstract class PlaygroundKubernetesResource : Resource, IPlatformResource
{
    protected PlaygroundKubernetesResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
    }

    public override ResourceName Name { get; }

    public PlatformName Platform => "kubernetes";
}

internal sealed class PlaygroundGateway : PlaygroundKubernetesResource
{
    private static readonly ResourceCategory _category = new("kubernetes.gatewayapi", "gateway");

    internal PlaygroundGateway(ResourceName name) : base(name)
    {
    }

    public override ResourceCategory Category => _category;

    public static ResourceId GetId(ResourceName name) => new(name, _category);
}

internal sealed class PlaygroundHttpRoute : PlaygroundKubernetesResource
{
    private static readonly ResourceCategory _category = new("kubernetes.gatewayapi", "httpRoute");

    internal PlaygroundHttpRoute(ResourceName name, PlaygroundGateway gateway, WebResource web) : base(name)
    {
        Gateway = gateway.Id;
        Backend = web.Id;
    }

    public override ResourceCategory Category => _category;

    public ResourceId Gateway { get; }

    public ResourceId Backend { get; }
}
