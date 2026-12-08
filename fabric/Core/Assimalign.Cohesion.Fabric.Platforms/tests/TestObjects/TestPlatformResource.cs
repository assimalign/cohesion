namespace Assimalign.Cohesion.Fabric.Platforms.Tests.TestObjects;

/// <summary>
/// A resource that only the named platform can apply.
/// </summary>
internal sealed class TestPlatformResource : Resource, IPlatformResource
{
    internal TestPlatformResource(ResourceName name, PlatformName platform)
    {
        Name = name;
        Platform = platform;
    }

    public PlatformName Platform { get; }

    public override ResourceName Name { get; }

    public override ResourceCategory Category { get; } = new("tests", "platform");
}
