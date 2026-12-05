using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class ProgramResourceProperties : ResourceProperties
{
    /// <summary>
    /// 
    /// </summary>
    public ProgramInfo Program { get; set; } = new();
}
