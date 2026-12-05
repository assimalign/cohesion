namespace Assimalign.Cohesion.Fabric.Identity.Tests.TestObjects;

internal sealed class TestAppResource : Resource
{
    public TestAppResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }

    public override ResourceCategory Category { get; } = new("test.app", "app");
}
