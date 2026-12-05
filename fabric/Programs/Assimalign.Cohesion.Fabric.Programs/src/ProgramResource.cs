using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the desired state common to project-backed resources.
/// </summary>
public abstract class ProgramResource<TProperties> : BindableResource<TProperties> 
    where TProperties : ProgramResourceProperties
{
    protected ProgramResource()
    {
    }
}
