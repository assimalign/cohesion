using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public record class ProgramInfo
{
    /// <inheritdoc />
    public string? ProjectPath { get; set; }

    /// <inheritdoc />
    public string? AssemblyName { get; set; }
}
