using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.Tests;

public sealed class NetworkingResourceTests
{
    private static readonly ResourceId _target = new("api", new("test", "services"));
    private static readonly ResourceId _gatewayId = new("shared", ResourceCategory.NetworkingGateway);

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - GatewayResource: Should snapshot named listeners and reject duplicate endpoints")]
    public async Task Gateway_WithNamedListeners_ShouldSnapshotThemAndRejectDuplicateEndpoints()
    {
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners["https"] = new() { Port = 443, Host = new ResourceValue<string>.Literal("*.example.com") };

        (await ValidateAsync(gateway)).ShouldBeEmpty();
        gateway.Properties.Listeners["duplicate"] = new() { Port = 443, Host = new ResourceValue<string>.Literal("*.EXAMPLE.com.") };

        gateway.Properties.Listeners["https"].Port.ShouldBe(443);
        AssertSingle(await ValidateAsync(gateway), "NetworkingGatewayListenerDuplicate", "listeners.duplicate");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResource: Should preserve direct visibility and refuse incompatible route options")]
    public async Task Exposure_WithDirectVisibility_ShouldPreserveItAndRefuseIncompatibleRouteOptions()
    {
        var exposure = Exposure();

        exposure.Properties.Visibility.ShouldBeNull();
        exposure.Properties.Ports.ShouldBe(["http"]);
        (await ValidateAsync(exposure)).ShouldBeEmpty();
        AssertSingle(await ValidateAsync(Exposure(properties => properties.Ports.Add("http"))), "NetworkingExposurePortDuplicate", "ports[1]");
        AssertSingle(await ValidateAsync(Exposure(properties => properties.Path = "/shop")), "NetworkingExposureRouteRequiresGateway", "gateway");
        AssertSingle(await ValidateAsync(Exposure(properties => { properties.Visibility = ExposureVisibility.Public; properties.Gateway = new(_gatewayId); })),
            "NetworkingExposureVisibilityWithGateway", "visibility");
        AssertSingle(await ValidateAsync(Exposure(properties => { properties.Gateway = new(_gatewayId); properties.Path = "shop"; })), "NetworkingExposurePathInvalid", "path");
        AssertSingle(await ValidateAsync(Exposure(properties => { properties.Gateway = new(_gatewayId); properties.Path = "/"; properties.StripPrefix = true; })),
            "NetworkingExposurePrefixRequiresPath", "stripPrefix");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResource: Should retain output references and reject invalid ports")]
    public async Task EgressRule_WithOutputReferences_ShouldRetainThemAndRejectInvalidPorts()
    {
        var gateway = new EgressGatewayResource("internet");
        var reference = new ResourceValue<string>.Output(new(new ResourceAddress(new ApplicationId(new TenantId("tenant"), "catalog"), _target), "dns"));

        var rule = EgressRule(properties => { properties.Through = gateway; properties.Host = reference; });

        rule.Properties.Host.ShouldBeSameAs(reference);
        rule.Properties.From.ShouldBe(_target);
        rule.Properties.Through.ShouldBe(new NetworkingGatewayReference<EgressGatewayResource>(gateway.Id));
        (await ValidateAsync(rule)).ShouldBeEmpty();
        rule.Properties.Port = 0;
        AssertSingle(await ValidateAsync(rule), "NetworkingEgressRulePortInvalid", "port");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - GatewayResourceDefinition: Should report a gateway without listeners")]
    public async Task ValidateAsync_WithoutListeners_ShouldReportListenerRequired()
        => AssertSingle(await ValidateAsync(new GatewayResource("shared")), "NetworkingGatewayListenerRequired", "listeners");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - GatewayResourceDefinition: Should report an empty listener name")]
    public async Task ValidateAsync_WithBlankListenerName_ShouldReportListenerNameInvalid()
    {
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners[" "] = new() { Port = 443 };

        AssertSingle(await ValidateAsync(gateway), "NetworkingGatewayListenerNameInvalid", "listeners");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - GatewayResourceDefinition: Should report a listener without a value")]
    public async Task ValidateAsync_WithNullListener_ShouldReportListenerMissing()
    {
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners["https"] = null!;

        AssertSingle(await ValidateAsync(gateway), "NetworkingGatewayListenerMissing", "listeners.https");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResourceDefinition: Should report an exposure without a target")]
    public async Task ValidateAsync_WithoutTarget_ShouldReportTargetRequired()
        => AssertSingle(await ValidateAsync(Exposure(properties => properties.Target = default)), "NetworkingExposureTargetRequired", "target");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResourceDefinition: Should report an exposure without ports")]
    public async Task ValidateAsync_WithoutPorts_ShouldReportPortRequired()
        => AssertSingle(await ValidateAsync(Exposure(properties => properties.Ports.Clear())), "NetworkingExposurePortRequired", "ports");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResourceDefinition: Should report an empty port name")]
    public async Task ValidateAsync_WithBlankPort_ShouldReportPortBlank()
        => AssertSingle(await ValidateAsync(Exposure(properties => properties.Ports.Add(""))), "NetworkingExposurePortBlank", "ports[1]");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResourceDefinition: Should report an undeclared visibility")]
    public async Task ValidateAsync_WithUndeclaredVisibility_ShouldReportVisibilityInvalid()
        => AssertSingle(await ValidateAsync(Exposure(properties => properties.Visibility = (ExposureVisibility)5)), "NetworkingExposureVisibilityInvalid", "visibility");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResourceDefinition: Should report an invalid literal host")]
    public async Task ValidateAsync_WithInvalidHost_ShouldReportHostInvalid()
        => AssertSingle(await ValidateAsync(Exposure(properties => { properties.Gateway = new(_gatewayId); properties.Host = new ResourceValue<string>.Literal("not a host"); })),
            "NetworkingExposureHostInvalid", "host");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResourceDefinition: Should report a rule without a source")]
    public async Task ValidateAsync_WithoutFrom_ShouldReportFromRequired()
        => AssertSingle(await ValidateAsync(EgressRule(properties => properties.From = default)), "NetworkingEgressRuleFromRequired", "from");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResourceDefinition: Should report a rule without an egress gateway")]
    public async Task ValidateAsync_WithoutThrough_ShouldReportThroughRequired()
        => AssertSingle(await ValidateAsync(EgressRule(properties => properties.Through = null)), "NetworkingEgressRuleThroughRequired", "through");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResourceDefinition: Should report a rule without a host")]
    public async Task ValidateAsync_WithoutHost_ShouldReportHostRequired()
        => AssertSingle(await ValidateAsync(EgressRule(properties => properties.Host = null)), "NetworkingEgressRuleHostRequired", "host");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResourceDefinition: Should report an invalid literal host")]
    public async Task ValidateAsync_WithInvalidRuleHost_ShouldReportHostInvalid()
        => AssertSingle(await ValidateAsync(EgressRule(properties => properties.Host = new ResourceValue<string>.Literal("bad host"))), "NetworkingEgressRuleHostInvalid", "host");

    [Theory(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResourceDefinition: Should report a port outside 1 to 65535")]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task ValidateAsync_WithPortOutOfRange_ShouldReportPortInvalid(int port)
        => AssertSingle(await ValidateAsync(EgressRule(properties => properties.Port = port)), "NetworkingEgressRulePortInvalid", "port");

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressGatewayResource: Should use the plain definition")]
    public async Task CreateDefinition_EgressGateway_ShouldBePlain()
    {
        var definition = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "web"))
            .AddResource(new EgressGatewayResource("internet")).Build().Definitions.ShouldHaveSingleItem();

        definition.GetType().ShouldBe(typeof(ResourceDefinition));
        (await ValidateAsync(new EgressGatewayResource("internet"))).ShouldBeEmpty();
    }

    internal static ExposureResource Exposure(Action<ExposureResourceProperties>? configure = null)
    {
        var exposure = new ExposureResource("route");
        exposure.Properties.Target = _target;
        exposure.Properties.Ports.Add("http");
        configure?.Invoke(exposure.Properties);
        return exposure;
    }

    internal static EgressRuleResource EgressRule(Action<EgressRuleResourceProperties>? configure = null)
    {
        var rule = new EgressRuleResource("outbound");
        rule.Properties.From = _target;
        rule.Properties.Through = new(new ResourceId("internet", ResourceCategory.NetworkingEgressGateway));
        rule.Properties.Host = new ResourceValue<string>.Literal("api.example.com");
        rule.Properties.Port = 443;
        configure?.Invoke(rule.Properties);
        return rule;
    }

    private static void AssertSingle(IReadOnlyList<ResourceDiagnostic> diagnostics, string code, string path)
    {
        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        diagnostic.Path.ShouldBe(path);
        diagnostic.Message.ShouldNotBeNullOrWhiteSpace();
    }

    private static async Task<IReadOnlyList<ResourceDiagnostic>> ValidateAsync(Resource resource)
    {
        var definition = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "web"))
            .AddResource(resource).Build().Definitions.ShouldHaveSingleItem();
        var context = new ResourceValidationContext();
        await definition.Resource.ValidateAsync(context);
        return context.Diagnostics;
    }
}
