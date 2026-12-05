using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the desired state common to project-backed resources.
/// </summary>
public abstract class ProgramResource<TProperties> : Resource<TProperties>
    where TProperties : ProgramResourceProperties
{
    protected ProgramResource()
    {
    }
}
