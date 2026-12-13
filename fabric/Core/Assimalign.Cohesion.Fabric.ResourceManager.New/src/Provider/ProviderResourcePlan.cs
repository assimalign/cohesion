using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The outcome of planning one resource.
/// </summary>
public sealed record class ProviderResourcePlan
{
    /// <summary>
    /// Gets the resources the planned resource owns. Each child is handled by the provider of its own category: planned
    /// and reconciled before its owner, and released after it.
    /// </summary>
    public IReadOnlyList<Resource> Children { get; init; } = [];
}