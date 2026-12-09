using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Names the program a project-backed resource runs.
/// </summary>
public record class ProgramInfo
{
    /// <summary>
    /// Gets or sets the path to the program's project.
    /// </summary>
    public string? ProjectPath { get; set; }

    /// <summary>
    /// Gets or sets the name of the program's assembly, when known.
    /// </summary>
    public string? AssemblyName { get; set; }

    /// <summary>
    /// Gets or sets the published container image for the program.
    /// </summary>
    public string? Image { get; set; }
}
