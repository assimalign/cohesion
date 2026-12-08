using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// What a provider receives to reconcile or release one resource.
/// </summary>
public sealed record class ResourceOperationContext
{
    /// <summary>
    /// Gets the resource's address.
    /// </summary>
    public required ResourceAddress Address { get; init; }

    /// <summary>
    /// Gets the resource's desired state.
    /// </summary>
    public required IResource Resource { get; init; }

    /// <summary>
    /// Gets the resource's plan.
    /// </summary>
    public required ResourcePlan Plan { get; init; }

    /// <summary>
    /// Gets the outputs recorded so far in the resource's application.
    /// </summary>
    public required IReadOnlyDictionary<ResourceOutputReference, string> Outputs { get; init; }
}
