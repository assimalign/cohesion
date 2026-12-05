namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class TestResource : Resource
{
    internal static ResourceCategory TestCategory { get; } = new("Tests", "resources");

    internal TestResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }
    public override ResourceCategory Category => TestCategory;
}
