using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class DefinedTestResource : Resource
{
    internal DefinedTestResource(ResourceName name)
    {
        Name = name;
    }

    public override ResourceName Name { get; }
    public override ResourceCategory Category => TestResource.TestCategory;

    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new TestResourceDefinition(this, dependsOn);
}
