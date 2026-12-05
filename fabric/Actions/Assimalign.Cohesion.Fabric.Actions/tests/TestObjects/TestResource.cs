namespace Assimalign.Cohesion.Fabric.Actions.Tests.TestObjects;

internal sealed class TestResource : Resource
{
    internal static ResourceCategory TestCategory { get; } = new("tests", "resource");

    internal TestResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }
    public override ResourceCategory Category => TestCategory;
}
