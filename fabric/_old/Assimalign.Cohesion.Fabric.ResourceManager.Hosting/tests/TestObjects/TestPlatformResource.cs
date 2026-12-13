using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestPlatformResource : Resource, IPlatformResource
{
    internal TestPlatformResource(ResourceName name, PlatformName platform) : base(name, TestResource.Owners)
    {
        Platform = platform;
    }

    public PlatformName Platform { get; }
}
