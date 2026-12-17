using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestPlatformResource : Resource, IPlatformResource
{
    internal TestPlatformResource(ResourceName name, PlatformName platform) : base(name, TestResource.Platforms)
    {
        Platform = platform;
        Properties = new PlatformProperties();
    }

    public PlatformName Platform { get; internal set; }

    private sealed class PlatformProperties : ResourceProperties;
}
