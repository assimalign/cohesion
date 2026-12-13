namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class TestResource(ResourceName name) : Resource(name, TestCategory)
{
    internal static ResourceCategory TestCategory { get; } = new("Tests", "resources");
}
