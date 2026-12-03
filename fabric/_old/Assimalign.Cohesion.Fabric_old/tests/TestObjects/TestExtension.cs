using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceModel.Tests.TestObjects;

internal sealed class TestHub;

internal sealed class TestExtension : FabricPlatformOptionsReader<TestHub>
{
    public TestExtension(string platform, string hostType)
    {
        Platform = new PlatformName(platform);
        HostType = new ResourceTypeName(hostType);
    }

    public override PlatformName Platform { get; }

    public override ResourceTypeName HostType { get; }

    public override IReadOnlyList<PlatformApiVersion> ApiVersions { get; } = [new("2026-12-01")];

    public override TestHub Read(PlatformApiVersion version, JsonElement block) => new();
}
