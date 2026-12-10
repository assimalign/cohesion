using System;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelProjectionTests
{
    private static readonly ResourceModelConverter _converter = ResourceModelConverter.Create(
        ChangeableTestResource.ChangeableCategory,
        Read,
        static (resource, writer) =>
        {
            var properties = (ChangeableTestProperties)resource.Properties!;
            writer.WritePropertyName("label");
            writer.WriteString(properties.Label);
            writer.WritePropertyName("owner");
            writer.WriteString(properties.Owner);
        });

    private static readonly ResourceModelSerializerReaderContext _context = new(new ResourceModelSerializerOptions { Converters = { _converter } });

    [Fact(DisplayName = "Cohesion Test [Fabric] - Resource documents: Should write only converter fields and accept the legacy state flag")]
    public void SerializeResource_WithConverter_ShouldWriteSelectedFieldsAndAcceptLegacyFlag()
    {
        var resource = new ChangeableTestResource("settings");
        resource.Properties.Label = "old";
        resource.Properties.Owner = "payments";

        var serializer = ResourceModelSerializer.Default;
        var bytes = serializer.SerializeResourceAsync(resource, _context);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var properties = root.GetProperty("properties");
        properties.GetProperty("label").GetString().ShouldBe("old");
        properties.GetProperty("owner").GetString().ShouldBe("payments");
        properties.TryGetProperty("internalNote", out _).ShouldBeFalse();
        root.TryGetProperty("allowStateChange", out _).ShouldBeFalse();

        var legacy = Encoding.UTF8.GetString(bytes.Span).Replace("\"properties\"", "\"allowStateChange\":false,\"properties\"", StringComparison.Ordinal);
        var application = new ApplicationId(new TenantId("test"), "app");
        var read = serializer.DeserializeResourceAsync(application, Encoding.UTF8.GetBytes(legacy), _context);

        var readProperties = read.ShouldBeOfType<ChangeableTestResource>().Properties;
        readProperties.Label.ShouldBe("old");
        readProperties.Owner.ShouldBe("payments");
        using var rewritten = JsonDocument.Parse(serializer.SerializeResourceAsync(read, _context));
        rewritten.RootElement.TryGetProperty("allowStateChange", out _).ShouldBeFalse();
    }

    private static IResource Read(ResourceAddress address, ResourceModelReader reader)
    {
        var resource = new ChangeableTestResource(address.Resource.Name);
        while (reader.Read() && reader.TokenType != ResourceModelTokenType.EndObject)
        {
            var name = reader.ReadPropertyName();
            reader.Read();
            switch (name)
            {
                case "label":
                    resource.Properties.Label = reader.ReadString();
                    break;
                case "owner":
                    resource.Properties.Owner = reader.ReadString();
                    break;
                default:
                    throw reader.UnexpectedProperty(name);
            }
        }
        return resource;
    }
}
