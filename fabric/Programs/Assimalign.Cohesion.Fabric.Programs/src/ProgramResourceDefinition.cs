using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class ProgramResourceDefinition<TResource, TProperties> : ResourceDefinition<TResource>
    where TProperties : ProgramResourceProperties
    where TResource : ProgramResource<TProperties>
{
    protected ProgramResourceDefinition(
        TResource resource, 
        IReadOnlyList<ResourceId> dependsOn) 
        : base(resource, dependsOn)
    {
    }
}
