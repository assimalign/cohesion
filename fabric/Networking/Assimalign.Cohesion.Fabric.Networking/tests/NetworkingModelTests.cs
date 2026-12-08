using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Fabric.Networking;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.Tests;

public sealed class NetworkingModelTests
{
    [Fact]
    public void Build_RecordsLocalRoutingAndEgressPrerequisites()
    {
        var api = new TestResource();
        var gatewayId = new ResourceId("shared", NetworkingResourceTypes.Gateways);
        var egressId = new ResourceId("internet", NetworkingResourceTypes.EgressGateways);
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.Networking.AddGateway("shared", Listeners());
        builder.Networking.AddEgressGateway("internet");
        builder.Networking.AddExposure(_ => new("route")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(gatewayId), Path = "/shop" },
        });
        builder.Networking.AddEgressRule(_ => new("outbound")
        {
            Properties =
            {
                From = api.Id,
                Through = new(egressId),
                Host = new ResourceValue<string>.Literal("api.example.com"),
                Port = 443,
            },
        });

        var model = builder.Build();

        model.Definitions.Single(entry => entry.Resource is ExposureResource).DependsOn.ShouldBe([api.Id, gatewayId]);
        model.Definitions.Single(entry => entry.Resource is EgressRuleResource).DependsOn.ShouldBe([api.Id, egressId]);
    }

    [Fact]
    public void Build_UsesAnImportedGatewayWithoutAddingItToTheLocalGraph()
    {
        var edge = CreateBuilder("edge");
        edge.Networking.AddGateway("shared", Listeners());
        var gatewayId = new ResourceId("shared", NetworkingResourceTypes.Gateways);
        var api = new TestResource();
        var builder = CreateBuilder("web");
        builder.AddRemoteModel(_ => edge.Build());
        builder.AddResource(api);
        builder.Networking.AddExposure(context => new("route")
        {
            Properties =
            {
                Target = api.Id,
                Ports = { "http" },
                Gateway = context.RemoteModels.Single().GetGatewayReference(gatewayId),
                Path = "/shop",
            },
        });

        var model = builder.Build();

        model.Definitions.Count.ShouldBe(2);
        var entry = model.Definitions.Single(item => item.Resource is ExposureResource);
        entry.DependsOn.ShouldBe([api.Id]);
        var gateway = ((ExposureResource)entry.Resource).Properties.Gateway;
        gateway.ShouldNotBeNull();
        gateway.Id.ShouldBe(gatewayId);
        gateway.Tenant.ShouldBe(edge.Build().Tenant);
        gateway.Application.ShouldBe(edge.Build().Application);
    }

    [Fact]
    public void Build_RejectsRepeatedRoutesToTheSameGateway()
    {
        var api = new TestResource();
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners["https"] = new() { Port = 443 };
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("first") { Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway } });
        builder.Networking.AddExposure(_ => new("second") { Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway, Path = "/" } });

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("already has a route");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should allow the same route on another host")]
    public void Build_WithSameRouteOnAnotherHost_ShouldBuild()
    {
        var api = new TestResource();
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners["https"] = new() { Port = 443 };
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("first") { Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway, Host = new ResourceValue<string>.Literal("a.example.com") } });
        builder.Networking.AddExposure(_ => new("second") { Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway, Host = new ResourceValue<string>.Literal("b.example.com") } });

        builder.Build().Definitions.Count.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should refuse a target that is not declared")]
    public void Build_WithUndeclaredTarget_ShouldThrow()
    {
        var builder = CreateBuilder("web");
        builder.Networking.AddExposure(_ => new("route") { Properties = { Target = new ResourceId("ghost", new("test", "services")), Ports = { "http" } } });

        Should.Throw<KeyNotFoundException>(() => builder.Build());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should refuse a local gateway of the wrong type")]
    public void Build_WithGatewayOfWrongType_ShouldThrow()
    {
        var api = new TestResource();
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.Networking.AddEgressGateway("internet");
        builder.Networking.AddExposure(_ => new("route")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(new ResourceId("internet", NetworkingResourceTypes.EgressGateways)) },
        });

        Should.Throw<InvalidOperationException>(() => builder.Build());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should refuse a remote gateway that no imported model declares")]
    public void Build_WithRemoteGatewayNotImported_ShouldThrow()
    {
        var api = new TestResource();
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        var elsewhere = new ApplicationId(new TenantId("tenant"), "edge");
        builder.Networking.AddExposure(_ => new("route")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(new ResourceId("shared", NetworkingResourceTypes.Gateways), elsewhere) },
        });

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("does not belong to a model imported from");
    }

    private static IResourceModelBuilder CreateBuilder(ApplicationName applicationName) =>
        new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), applicationName));

    private static IReadOnlyDictionary<string, GatewayListener> Listeners() =>
        new Dictionary<string, GatewayListener> { ["https"] = new() { Port = 443 } };

    private sealed class TestResource : Resource
    {
        public override ResourceName Name { get; } = "api";

        public override ResourceCategory Category { get; } = new("test", "services");
    }
}
