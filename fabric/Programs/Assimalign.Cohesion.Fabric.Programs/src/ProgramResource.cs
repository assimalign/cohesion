using System;

using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the desired state common to project-backed resources.
/// </summary>
/// <typeparam name="TProperties">The type of the resource's properties, which carry the program it runs.</typeparam>
public abstract class ProgramResource<TProperties> : Resource<TProperties>, IProgramResource
    where TProperties : ProgramResourceProperties
{
    /// <summary>
    /// Creates a project-backed resource.
    /// </summary>
    protected ProgramResource()
    {
    }

    ResourceDefinition IProgramResource.WithImage(string image, IReadOnlyList<ResourceId> dependsOn)
    {
        var copy = (ProgramResource<TProperties>)Detach();
        copy.Properties.Program = Properties.Program with { Image = image };
        return copy.CreateDefinition(dependsOn);
    }
}
