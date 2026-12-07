using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class MisdefinedTestResource : Resource
{
    private readonly IResource _other;

    internal MisdefinedTestResource(ResourceName name, IResource other)
    {
        Name = name;
        _other = other;
    }

    public override ResourceName Name { get; }
    public override ResourceCategory Category => TestResource.TestCategory;

    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new(_other, dependsOn);
}
