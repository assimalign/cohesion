using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Networking;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceModel.Tests;

public sealed class NetworkingResourceTests
{
    [Fact]
    public void Gateway_SnapshotsNamedListenersAndRejectsDuplicateEndpoints()
    {
        var listeners = new Dictionary<string, GatewayListener>
        {
            ["https"] = new() { Port = 443, Host = new ResourceValue<string>.Literal("*.example.com") },
        };

        var gateway = new GatewayResource("shared", listeners);
        listeners["duplicate"] = new() { Port = 443, Host = new ResourceValue<string>.Literal("*.EXAMPLE.com") };

        gateway.Listeners.Count.ShouldBe(1);
        gateway.Listeners["https"].Port.ShouldBe(443);
        Should.Throw<ArgumentException>(() => new GatewayResource("duplicate", listeners));
    }

    [Fact]
    public void Exposure_PreservesDirectVisibilityAndRefusesIncompatibleRouteOptions()
    {
        var target = new TestResource();
        var exposure = new ExposureResource("direct", target, ["http"]);
        var gateway = new GatewayResource("shared", new Dictionary<string, GatewayListener>
        {
            ["https"] = new() { Port = 443 },
        });

        exposure.Visibility.ShouldBe(ExposureVisibility.Internal);
        exposure.Ports.ShouldBe(["http"]);
        Should.Throw<ArgumentException>(() => new ExposureResource("duplicate", target, ["http", "http"]));
        Should.Throw<ArgumentException>(() => new ExposureResource("missing-gateway", target, ["http"], path: "/shop"));
        Should.Throw<ArgumentException>(() => new ExposureResource("visibility", target, ["http"], ExposureVisibility.Public, gateway));
        Should.Throw<ArgumentException>(() => new ExposureResource("path", target, ["http"], gateway: gateway, path: "shop"));
        Should.Throw<ArgumentException>(() => new ExposureResource("prefix", target, ["http"], gateway: gateway, path: "/", stripPrefix: true));
    }

    [Fact]
    public void EgressRule_RetainsOutputReferencesAndRejectsInvalidPorts()
    {
        var source = new TestResource();
        var gateway = new EgressGatewayResource("internet");
        var reference = new ResourceValue<string>.Output(new("tenant", "catalog", source.Id, "dns"));

        var rule = new EgressRuleResource("api-egress", source, gateway, reference, 443);

        rule.Host.ShouldBeSameAs(reference);
        rule.From.ShouldBeSameAs(source);
        rule.Through.ShouldBeSameAs(gateway);
        Should.Throw<ArgumentOutOfRangeException>(() => new EgressRuleResource("port", source, gateway, reference, 0));
    }

    private sealed class TestResource : Resource
    {
        public override ResourceName Name { get; } = "api";

        public override ResourceCategory Category { get; } = new("test", "services");
    }
}
