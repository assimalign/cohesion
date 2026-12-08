namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;

/// <summary>
/// A resource that is not a Web resource.
/// </summary>
internal sealed class TestResource : Resource
{
    internal static ResourceCategory Observers { get; } = new("tests", "observer");

    internal TestResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }

    public override ResourceCategory Category => Observers;
}
