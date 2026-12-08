using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The properties common to project-backed resources.
/// </summary>
public abstract class ProgramResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets or sets the program the resource runs.
    /// </summary>
    public ProgramInfo Program { get; set; } = new();
}
