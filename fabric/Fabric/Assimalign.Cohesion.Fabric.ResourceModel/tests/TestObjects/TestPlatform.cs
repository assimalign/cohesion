using System;

namespace Assimalign.Cohesion.Fabric.ResourceModel.Tests.TestObjects;

internal sealed class TestPlatform : FabricPlatform
{
    private readonly Action<IFabricPlatformRegistry> _configure;
    private readonly PlatformName _name;

    public TestPlatform(Action<IFabricPlatformRegistry> configure, string? name = "test")
    {
        _configure = configure;
        _name = name is null ? default : new PlatformName(name);
    }

    public override PlatformName Name => _name;

    public override ApiVersion ContractVersion { get; } = new("2026-12-01");

    public override void Configure(IFabricPlatformRegistry platform) => _configure(platform);
}
