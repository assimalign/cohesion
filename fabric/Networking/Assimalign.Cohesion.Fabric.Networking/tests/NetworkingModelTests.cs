using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Fabric.Networking;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.Tests;

public sealed class NetworkingModelTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should record the prerequisites of local routing and egress")]
    public void Build_WithLocalRoutingAndEgress_ShouldRecordPrerequisites()
    {
        var api = new TestResource();
        var gatewayId = new ResourceId("shared", ResourceCategory.NetworkingGateway);
        var egressId = new ResourceId("internet", ResourceCategory.NetworkingEgressGateway);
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

        model.Definitions.Single(entry => entry.Resource is ExposureResource).Resource.DependsOn.ShouldBe([api.Id, gatewayId]);
        model.Definitions.Single(entry => entry.Resource is EgressRuleResource).Resource.DependsOn.ShouldBe([api.Id, egressId]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should use an imported gateway without adding it to the local graph")]
    public void Build_WithImportedGateway_ShouldLeaveItOutOfTheLocalGraph()
    {
        var edge = CreateBuilder("edge");
        edge.Networking.AddGateway("shared", Listeners());
        var gatewayId = new ResourceId("shared", ResourceCategory.NetworkingGateway);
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
        entry.Resource.DependsOn.ShouldBe([api.Id]);
        var gateway = ((ExposureResource)entry.Resource).Properties.Gateway;
        gateway.ShouldNotBeNull();
        gateway.Id.ShouldBe(gatewayId);
        edge.Build().Scope.IsApplication(out var application).ShouldBeTrue();
        gateway.Tenant.ShouldBe(application.Tenant);
        gateway.Application.ShouldBe(application);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should reject repeated routes to the same gateway")]
    public void Build_WithRepeatedRoutesToTheSameGateway_ShouldThrow()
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
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(new ResourceId("internet", ResourceCategory.NetworkingEgressGateway)) },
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
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(new ResourceId("shared", ResourceCategory.NetworkingGateway), elsewhere) },
        });

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("does not belong to a model imported from");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should treat a reference that names the local application as the same local gateway")]
    public void Build_WithLocalGatewayNamedTwoWays_ShouldRefuseDuplicateRoute()
    {
        var api = new TestResource();
        var gateway = LocalGateway();
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("first")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(gateway.Id), Host = new ResourceValue<string>.Literal("shop.example.com"), Path = "/shop" },
        });
        builder.Networking.AddExposure(_ => new("second")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(gateway.Id, new ApplicationId(new TenantId("tenant"), "web")), Host = new ResourceValue<string>.Literal("SHOP.example.com."), Path = "/shop" },
        });

        var message = Should.Throw<InvalidOperationException>(() => builder.Build()).Message;

        message.ShouldContain(gateway.Id.Value);
        message.ShouldContain("SHOP.example.com.");
        message.ShouldContain("/shop");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should resolve a reference that names the local application through the local model")]
    public void Build_WithReferenceNamingLocalApplication_ShouldResolveLocally()
    {
        var api = new TestResource();
        var gateway = LocalGateway();
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("route")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(gateway.Id, new ApplicationId(new TenantId("tenant"), "web")), Path = "/shop" },
        });

        var model = builder.Build();

        model.Definitions.Single(entry => entry.Resource is ExposureResource).Resource.DependsOn.ShouldBe([api.Id, gateway.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should look up a reference to another application among the imported models only")]
    public void Build_WithReferenceNamingOtherApplication_ShouldStayRemote()
    {
        var api = new TestResource();
        var gateway = LocalGateway();
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("route")
        {
            Properties = { Target = api.Id, Ports = { "http" }, Gateway = new(gateway.Id, new ApplicationId(new TenantId("tenant"), "edge")) },
        });

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("does not belong to a model imported from");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Networking] - NetworkingSection: Should name the gateway, the host and the path of a repeated route")]
    [InlineData("literal", "host 'shop.example.com'")]
    [InlineData("output", "the host from output 'dns' of 'tenants/tenant/applications/catalog/providers/test/services/resources/api'")]
    [InlineData("none", "no host")]
    public void Build_WithRepeatedRoute_ShouldDescribeGatewayHostAndPath(string kind, string host)
    {
        var api = new TestResource();
        var gateway = LocalGateway();
        ResourceValue<string>? value = kind switch
        {
            "literal" => new ResourceValue<string>.Literal("shop.example.com"),
            "output" => new ResourceValue<string>.Output(new(new ResourceAddress(new ApplicationId(new TenantId("tenant"), "catalog"), api.Id), "dns")),
            _ => null,
        };
        var builder = CreateBuilder("web");
        builder.AddResource(api);
        builder.AddResource(gateway);
        builder.Networking.AddExposure(_ => new("first") { Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway, Host = value, Path = "/shop" } });
        builder.Networking.AddExposure(_ => new("second") { Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway, Host = value, Path = "/shop" } });

        var message = Should.Throw<InvalidOperationException>(() => builder.Build()).Message;

        message.ShouldBe("Gateway '" + gateway.Id.Value + "' already has a route with " + host + " and path '/shop'.");
    }

    private static GatewayResource LocalGateway()
    {
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners["https"] = new() { Port = 443 };
        return gateway;
    }

    private static ResourceModelBuilder CreateBuilder(ApplicationName applicationName) =>
        new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), applicationName));

    private static IReadOnlyDictionary<string, GatewayListener> Listeners() =>
        new Dictionary<string, GatewayListener> { ["https"] = new() { Port = 443 } };

    private sealed class TestResource() : Resource("api", new("test", "services"));
}
