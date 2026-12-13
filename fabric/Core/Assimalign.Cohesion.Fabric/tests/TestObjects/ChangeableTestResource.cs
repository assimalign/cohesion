namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class ChangeableTestResource(ResourceName name) : Resource<ChangeableTestProperties>(name, ChangeableCategory, new())
{
    internal static ResourceCategory ChangeableCategory { get; } = new("Tests", "changeables");

    internal ResourceAddress RefreshedAddress { get; private set; }

    protected override void OnPropertiesUpdated(ResourceAddress address) => RefreshedAddress = address;
}
