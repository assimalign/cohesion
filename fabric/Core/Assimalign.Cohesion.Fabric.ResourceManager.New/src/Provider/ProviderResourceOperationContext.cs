using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Provider;

/// <summary>
/// What a provider receives to reconcile or release one resource.
/// </summary>
public sealed record class ProviderResourceOperationContext
{
    /// <summary>
    /// Gets the resource's address.
    /// </summary>
    public required ResourceAddress Address { get; init; }

    /// <summary>
    /// Gets the resource's desired state.
    /// </summary>
    public required Resource Resource { get; init; }

    /// <summary>
    /// Gets the resource's plan.
    /// </summary>
    public required ProviderResourcePlan Plan { get; init; }

    /// <summary>
    /// Gets the ready local outputs and referenced outputs from other committed scopes.
    /// </summary>
    public required IReadOnlyDictionary<ResourceOutputReference, string> Outputs { get; init; }
}
