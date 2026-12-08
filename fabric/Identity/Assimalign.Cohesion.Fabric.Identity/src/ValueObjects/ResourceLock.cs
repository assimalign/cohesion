using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Specifies the changes a resource lock prevents.
/// </summary>
public enum ResourceLock
{
    /// <summary>
    /// Prevents deletion of the resource.
    /// </summary>
    CannotDelete = 1,

    /// <summary>
    /// Prevents changes to the resource.
    /// </summary>
    ReadOnly = 2,
}