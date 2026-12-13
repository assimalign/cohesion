using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// What a provider observed after reconciling a resource.
/// </summary>
public sealed record class ResourceReconcileResult
{
    /// <summary>
    /// Gets the observed state.
    /// </summary>
    public required ResourceReconcileState State { get; init; }

    /// <summary>
    /// Gets the outputs the resource publishes, by output name.
    /// </summary>
    public IReadOnlyDictionary<string, string> Outputs { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets the diagnostics the reconcile reported.
    /// </summary>
    public IReadOnlyList<ResourceDiagnostic> Diagnostics { get; init; } = [];
}
