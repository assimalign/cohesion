namespace Assimalign.Cohesion.Fabric.Platforms.Tests.TestObjects;

/// <summary>
/// A portable resource: it names no platform.
/// </summary>
internal sealed class TestResource : Resource
{
    internal TestResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }

    public override ResourceCategory Category { get; } = new("tests", "portable");
}
