using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Internal;

internal interface IProgramResource
{
    ResourceDefinition WithImage(string image, IReadOnlyList<ResourceId> dependsOn);
}
