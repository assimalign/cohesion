using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class ChangeableTestResource : Resource<ChangeableTestProperties>
{
    internal static ResourceCategory ChangeableCategory { get; } = new("Tests", "changeables");

    internal ChangeableTestResource(ResourceName name)
    {
        Name = name;
        Properties = new ChangeableTestProperties();
    }

    public override ResourceName Name { get; }
    public override ResourceCategory Category => ChangeableCategory;

    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new ChangeableTestDefinition(this, dependsOn);
}
