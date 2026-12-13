namespace Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

/// <summary>
/// A resource with a name and nothing else.
/// </summary>
internal sealed class TestResource : Resource
{
    internal TestResource(ResourceName name) : base(name, new("Tests", "resources"))
    {
    }
}
