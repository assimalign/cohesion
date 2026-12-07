using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Fabric.Networking;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceModel.Tests;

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
        builder.Networking.AddExposure(context => new(
            "route", context.Require(api.Id), ["http"],
            gateway: (GatewayResource)context.Require(gatewayId), path: "/shop"));
        builder.Networking.AddEgressRule(context => new(
            "outbound", context.Require(api.Id), (EgressGatewayResource)context.Require(egressId),
            new ResourceValue<string>.Literal("api.example.com"), 443));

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
        builder.Networking.AddExposure(context => new(
            "route", context.Require(api.Id), ["http"],
            gateway: context.RemoteModels.Single().GetGatewayReference(gatewayId), path: "/shop"));

        var model = builder.Build();

        model.Definitions.Count.ShouldBe(2);
        var entry = model.Definitions.Single(item => item.Resource is ExposureResource);
        entry.DependsOn.ShouldBe([api.Id]);
        var gateway = ((ExposureResource)entry.Resource).GatewayReference;
        gateway.ShouldNotBeNull();
        gateway.Resource.Id.ShouldBe(gatewayId);
        gateway.Tenant.ShouldBe(edge.Build().Tenant);
        gateway.Application.ShouldBe(edge.Build().Application);
    }

    [Fact]
    public void Build_RejectsRepeatedRoutesToTheSameGateway()
    {
        var api = new TestResource();
        var gateway = new GatewayResource("shared", Listeners());
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("first", api, ["http"], gateway: gateway));
        builder.Networking.AddExposure(_ => new("second", api, ["http"], gateway: gateway, path: "/"));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("already has a route");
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
