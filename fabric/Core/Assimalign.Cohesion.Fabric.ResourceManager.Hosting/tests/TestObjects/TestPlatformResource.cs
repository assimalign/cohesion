using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestPlatformResource : Resource, IPlatformResource
{
    internal TestPlatformResource(ResourceName name, PlatformName platform)
    {
        Name = name;
        Platform = platform;
    }

    public PlatformName Platform { get; }

    public override ResourceName Name { get; }

    public override ResourceCategory Category => TestResource.Owners;
}
