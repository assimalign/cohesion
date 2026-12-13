namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;

/// <summary>
/// A resource that is not a Web resource.
/// </summary>
internal sealed class TestResource : Resource
{
    internal static ResourceCategory Observers { get; } = new("tests", "observer");

    internal TestResource(ResourceName name) : base(name, Observers)
    {
    }
}
