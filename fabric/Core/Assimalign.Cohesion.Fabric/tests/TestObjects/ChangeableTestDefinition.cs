using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class ChangeableTestDefinition : ResourceDefinition<ChangeableTestResource>
{
    private static readonly IReadOnlyList<ResourceWritableProperty> _writable =
    [
        ResourceWritableProperty.Create<ChangeableTestProperties, string>("label", static (properties, value) => properties.Label = value),
    ];

    internal ChangeableTestDefinition(ChangeableTestResource resource, IReadOnlyList<ResourceId> dependsOn)
        : base(resource, dependsOn)
    {
    }

    public override IReadOnlyList<ResourceWritableProperty> Writable => _writable;
}
