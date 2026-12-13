namespace Assimalign.Cohesion.Fabric.Platforms.Tests.TestObjects;

/// <summary>
/// A portable resource: it names no platform.
/// </summary>
internal sealed class TestResource : Resource
{
    internal TestResource(ResourceName name) : base(name, new("tests", "portable"))
    {
    }
}
