namespace Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

/// <summary>
/// A resource with a name and nothing else.
/// </summary>
internal sealed class TestResource : Resource
{
    internal TestResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }

    public override ResourceCategory Category { get; } = new("Tests", "resources");
}
