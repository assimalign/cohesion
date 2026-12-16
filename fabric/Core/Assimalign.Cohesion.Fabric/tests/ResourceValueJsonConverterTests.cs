using System.Buffers;
using System.Text;
using System.Text.Json;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

using Assimalign.Cohesion.Fabric.Serialization.Json;

public sealed class ResourceValueJsonConverterTests
{
    private const string _tenantPath = "tenants/contoso/providers/cohesion.web/app/resources/catalog";
    private const string _applicationPath = "tenants/contoso/applications/storefront/providers/cohesion.web/app/resources/catalog";

    private static readonly JsonSerializerOptions _options = new();

    [Theory(DisplayName = "Cohesion Test [Fabric] - ResourceValue JSON: Should round-trip output addresses in both scopes")]
    [InlineData(false, _tenantPath)]
    [InlineData(true, _applicationPath)]
    public void RoundTrip_WithScopedOutput_ShouldPreserveAddress(bool applicationScoped, string path)
    {
        // Arrange
        var tenant = new TenantId("contoso");
        ResourceScope scope = applicationScoped ? new ApplicationId(tenant, "storefront") : tenant;
        ResourceId id = "cohesion.web/app/catalog";
        var value = new ResourceValue<string>.Output(new ResourceOutputReference(new ResourceAddress(scope, id), "url"));
        var bytes = new ArrayBufferWriter<byte>();

        // Act
        using (var writer = new Utf8JsonWriter(bytes))
        {
            new ResourceValueJsonConverter<string>().Write(writer, value, _options);
        }
        var json = Encoding.UTF8.GetString(bytes.WrittenSpan);

        // Assert
        json.ShouldBe($$"""{"$ref":"{{path}}","output":"url"}""");
        Read(json).ShouldBe(value);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - ResourceValue JSON: Should reject malformed output references")]
    [InlineData("tenant/contoso/providers/cohesion.web/app/resources/catalog", "")]
    [InlineData("tenants/contoso/apps/storefront/providers/cohesion.web/app/resources/catalog", "")]
    [InlineData(_tenantPath + "/extra", "")]
    [InlineData("tenants/contoso/applications/storefront/providers/cohesion.web/app/resources", "")]
    [InlineData(_tenantPath, ",\"extra\":true")]
    [InlineData(_applicationPath, ",\"extra\":true")]
    [InlineData("tenants/Contoso/providers/cohesion.web/app/resources/catalog", "")]
    [InlineData("tenants/contoso/applications/Storefront/providers/cohesion.web/app/resources/catalog", "")]
    public void Read_WithMalformedOutputReference_ShouldReject(string path, string fields)
    {
        // Arrange
        var json = $$"""{"$ref":"{{path}}","output":"url"{{fields}} }""";

        // Act & Assert
        Should.Throw<JsonException>(() => Read(json));
    }

    private static ResourceValue<string> Read(string json)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        reader.Read();
        return new ResourceValueJsonConverter<string>().Read(ref reader, typeof(ResourceValue<string>), _options);
    }
}
