namespace Assimalign.Cohesion.Fabric.Platforms.Tests.TestObjects;

/// <summary>
/// A resource that only the named platform can apply.
/// </summary>
internal sealed class TestPlatformResource : Resource, IPlatformResource
{
    internal TestPlatformResource(ResourceName name, PlatformName platform) : base(name, new("tests", "platform"))
    {
        Platform = platform;
    }

    public PlatformName Platform { get; }
}
