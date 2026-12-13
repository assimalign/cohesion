namespace Assimalign.Cohesion.Fabric.ResourceManager.Tests.TestObjects;

internal sealed class TestResource : Resource
{
    internal static ResourceCategory TestCategory { get; } = new("tests", "resources");

    internal TestResource(ResourceName name) : base(name, TestCategory)
    {
    }
}
