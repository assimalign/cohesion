using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A failure reported by a resource manager operation.
/// </summary>
/// <param name="Code">The programmatic error code.</param>
/// <param name="Message">The description of the failure.</param>
public sealed record ResourceManagerError(string Code, string Message)
{
    /// <summary>
    /// Gets the revision that was current when the operation failed.
    /// </summary>
    public long Revision { get; init; }

    /// <summary>
    /// Gets the diagnostics from admission, reconciliation or release.
    /// </summary>
    public IReadOnlyList<ResourceDiagnostic> Diagnostics { get; init; } = [];
}
