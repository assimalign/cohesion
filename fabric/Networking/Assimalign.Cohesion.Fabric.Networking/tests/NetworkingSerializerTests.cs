using System.IO;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Networking;
using Assimalign.Cohesion.Fabric.Serialization;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Fabric.Networking.Tests;

public sealed class NetworkingSerializerTests
{
    private static readonly ApplicationId _application = new(new TenantId("tenant"), "web");
    private static readonly ApplicationId _remote = new(new TenantId("tenant"), "edge");
    private static readonly ResourceId _target = new("api", new("test", "services"));
    private const string application = "tenants/tenant/applications/web";

    private readonly ITestOutputHelper _output;

    public NetworkingSerializerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - GatewayResource: Should round trip a gateway through the serializer")]
    public async Task Serializer_WithGateway_ShouldRoundTrip()
    {
        // Arrange
        var gateway = new GatewayResource("shared");
        gateway.Properties.Listeners["https"] = new() { Port = 443, Host = new ResourceValue<string>.Literal("*.example.com") };
        gateway.Properties.Listeners["http"] = new() { Port = 80 };

        // Act
        var (json, copy) = await RoundTripAsync<GatewayResource, GatewayResourceDefinition>(gateway);

        // Assert
        json.ShouldContain("\"properties\":{\"listeners\":{\"https\":{\"port\":443,\"host\":\"*.example.com\"},\"http\":{\"port\":80}}}", Case.Sensitive);
        copy.Id.ShouldBe(gateway.Id);
        copy.Properties.Listeners.Count.ShouldBe(2);
        copy.Properties.Listeners["https"].ShouldBe(gateway.Properties.Listeners["https"]);
        copy.Properties.Listeners["http"].ShouldBe(gateway.Properties.Listeners["http"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressGatewayResource: Should round trip an egress gateway through the serializer")]
    public async Task Serializer_WithEgressGateway_ShouldRoundTrip()
    {
        // Arrange
        var gateway = new EgressGatewayResource("internet");
        var original = new ResourceModelBuilder(_application).AddResource(gateway).Build();

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);

        // Assert
        json.ShouldContain("\"properties\":{}", Case.Sensitive);
        read.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<EgressGatewayResource>().Id.ShouldBe(gateway.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResource: Should round trip a routed exposure through a remote gateway")]
    public async Task Serializer_WithRoutedExposure_ShouldRoundTrip()
    {
        // Arrange
        var exposure = NetworkingResourceTests.Exposure(properties =>
        {
            properties.Ports.Add("admin");
            properties.Gateway = new(new ResourceId("shared", ResourceCategory.NetworkingGateway), _remote);
            properties.Host = new ResourceValue<string>.Literal("shop.example.com");
            properties.Path = "/shop";
            properties.StripPrefix = true;
        });

        // Act
        var (json, copy) = await RoundTripAsync<ExposureResource, ExposureResourceDefinition>(exposure);

        // Assert
        json.ShouldContain("\"gateway\":{\"resource\":\"cohesion.networking/gateway/shared\",\"application\":\"tenants/tenant/applications/edge\"}", Case.Sensitive);
        copy.Properties.Target.ShouldBe(_target);
        copy.Properties.Ports.ShouldBe(["http", "admin"]);
        copy.Properties.Visibility.ShouldBeNull();
        copy.Properties.Gateway.ShouldBe(exposure.Properties.Gateway);
        copy.Properties.Gateway!.Tenant.ShouldBe(new TenantId("tenant"));
        copy.Properties.Host.ShouldBe(exposure.Properties.Host);
        copy.Properties.Path.ShouldBe("/shop");
        copy.Properties.StripPrefix.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ExposureResource: Should round trip a direct exposure with its visibility")]
    public async Task Serializer_WithDirectExposure_ShouldRoundTrip()
    {
        // Arrange
        var exposure = NetworkingResourceTests.Exposure(properties => properties.Visibility = ExposureVisibility.Public);

        // Act
        var (json, copy) = await RoundTripAsync<ExposureResource, ExposureResourceDefinition>(exposure);

        // Assert
        json.ShouldContain("\"properties\":{\"target\":\"test/services/api\",\"ports\":[\"http\"],\"visibility\":\"Public\",\"stripPrefix\":false}", Case.Sensitive);
        copy.Properties.Visibility.ShouldBe(ExposureVisibility.Public);
        copy.Properties.Gateway.ShouldBeNull();
        copy.Properties.Host.ShouldBeNull();
        copy.Properties.Path.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - EgressRuleResource: Should round trip a rule with an output host")]
    public async Task Serializer_WithEgressRule_ShouldRoundTrip()
    {
        // Arrange
        var host = new ResourceValue<string>.Output(new("tenant", "catalog", _target, "dns"));
        var rule = NetworkingResourceTests.EgressRule(properties => properties.Host = host);

        // Act
        var (json, copy) = await RoundTripAsync<EgressRuleResource, EgressRuleResourceDefinition>(rule);

        // Assert
        json.ShouldContain("\"from\":\"test/services/api\",\"through\":{\"resource\":\"cohesion.networking/egressGateway/internet\"}", Case.Sensitive);
        copy.Properties.From.ShouldBe(_target);
        copy.Properties.Through.ShouldBe(rule.Properties.Through);
        copy.Properties.Host.ShouldBe(host);
        copy.Properties.Port.ShouldBe(443);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Networking] - Networking resources: Should refuse a document they cannot read and name the cause")]
    [InlineData("gateway/shared", "{\"listeners\":{\"https\":{\"host\":\"example.com\"}}}", "listeners.https.port")]
    [InlineData("gateway/shared", "{\"listeners\":{\"https\":{\"port\":70000}}}", "listeners.https")]
    [InlineData("gateway/shared", "{\"listeners\":{},\"tls\":true}", "tls")]
    [InlineData("egressGateway/internet", "{\"region\":\"west\"}", "region")]
    [InlineData("exposure/route", "{\"ports\":[\"http\"]}", "target")]
    [InlineData("exposure/route", "{\"target\":\"api\",\"ports\":[\"http\"]}", "target")]
    [InlineData("exposure/route", "{\"target\":\"test/services/api\",\"ports\":[\"http\"],\"visibility\":\"Open\"}", "visibility")]
    [InlineData("exposure/route", "{\"target\":\"test/services/api\",\"ports\":[\"http\"],\"visibility\":\"1\"}", "visibility")]
    [InlineData("exposure/route", "{\"target\":\"test/services/api\",\"ports\":[\"http\"],\"gateway\":{\"application\":\"tenants/tenant/applications/edge\"}}", "gateway.resource")]
    [InlineData("exposure/route", "{\"target\":\"test/services/api\",\"ports\":[\"http\"],\"gateway\":{\"resource\":\"cohesion.networking/gateway/shared\",\"application\":\"edge\"}}", "gateway.application")]
    [InlineData("exposure/route", "{\"target\":\"test/services/api\",\"ports\":[\"http\"],\"weight\":2}", "weight")]
    [InlineData("egressRule/outbound", "{\"port\":443}", "from")]
    [InlineData("egressRule/outbound", "{\"from\":\"test/services/api\",\"port\":4294967296}", "port")]
    [InlineData("egressRule/outbound", "{\"from\":\"test/services/api\",\"protocol\":\"tcp\"}", "protocol")]
    public async Task Serializer_WithUnreadableResource_ShouldThrow(string resource, string properties, string cause)
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(Document(resource, properties)));

        // Assert
        _output.WriteLine(exception.ToString());
        exception.ToString().ShouldContain(cause, Case.Sensitive);
    }

    private async Task<(string Json, TResource Copy)> RoundTripAsync<TResource, TDefinition>(TResource resource)
        where TResource : Resource
    {
        var original = new ResourceModelBuilder(_application).AddResource(resource).Build();
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var entry = (await ReadAsync(json)).Definitions.ShouldHaveSingleItem();
        entry.ShouldBeOfType<TDefinition>();
        var copy = entry.Resource.ShouldBeOfType<TResource>();
        copy.Id.ShouldBe(resource.Id);
        return (json, copy);
    }

    private static string Document(string resource, string properties)
        => "{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.networking/" + resource + "\",\"properties\":" + properties + "}]}";

    private static async Task<string> WriteAsync(IResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(model, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<IResourceModel> ReadAsync(string json)
    {
        var context = new ResourceModelSerializerContext()
            .Add<GatewayResource>()
            .Add<EgressGatewayResource>()
            .Add<ExposureResource>()
            .Add<EgressRuleResource>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream, context);
    }
}
