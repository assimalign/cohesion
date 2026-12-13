using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The properties common to project-backed resources.
/// </summary>
public abstract class ProgramResourceProperties : ResourceProperties
{
    /// <inheritdoc />
    public ProgramInfo Program { get; set; } = new();
}
