using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Tests.TestObjects;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelProjectionTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Resource documents: Should write only converter fields and accept the legacy state flag")]
    public async Task SerializeResource_ShouldWriteSelectedFieldsAndAcceptLegacyFlag()
    {
        var resource = new ChangeableTestResource("settings");
        resource.Properties!.Label = "old";
        resource.Properties.Owner = "payments";
        var serializer = ResourceModelSerializer.Default;
        using var stream = new MemoryStream();
        await serializer.SerializeResourceAsync(stream, resource);
        using var document = JsonDocument.Parse(stream.ToArray());
        var root = document.RootElement;
        var properties = root.GetProperty("properties");
        properties.GetProperty("label").GetString().ShouldBe("old");
        properties.GetProperty("owner").GetString().ShouldBe("payments");
        properties.TryGetProperty("internalNote", out _).ShouldBeFalse();
        root.TryGetProperty("allowStateChange", out _).ShouldBeFalse();

        var legacy = root.GetRawText().Replace("\"properties\"", "\"allowStateChange\":false,\"properties\"", StringComparison.Ordinal);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(legacy));
        var read = await serializer.DeserializeResourceAsync<ChangeableTestResource>(input);
        read.Properties!.Label.ShouldBe("old");
        read.Properties.Owner.ShouldBe("payments");
        using var rewritten = new MemoryStream();
        await serializer.SerializeResourceAsync(rewritten, read);
        Encoding.UTF8.GetString(rewritten.ToArray()).ShouldNotContain("allowStateChange");
    }
}
