using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the desired state common to project-backed resources.
/// </summary>
/// <typeparam name="TProperties">The type of the resource's properties, which carry the program it runs.</typeparam>
public abstract class ProgramResource<TProperties> : Resource<TProperties>
    where TProperties : ProgramResourceProperties
{
    /// <summary>
    /// Creates a project-backed resource.
    /// </summary>
    protected ProgramResource()
    {
    }
}
