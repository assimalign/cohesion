using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Internal;

internal interface IProgramResource
{
    Resource WithImage(string image, IReadOnlyList<ResourceId> dependsOn);
}
