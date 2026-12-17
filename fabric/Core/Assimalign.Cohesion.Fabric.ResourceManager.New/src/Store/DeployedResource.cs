using System;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Store;

/// <summary>
/// Records one applied resource and its UTF-8 Core resource document.
/// </summary>
/// <param name="Id">The local resource ID.</param>
/// <param name="Owner">The parent ID for an owned child, or null for a model definition.</param>
/// <param name="State">The provider's last observation.</param>
/// <param name="Document">The resource as written by its category codec.</param>
public sealed record DeployedResource(ResourceId Id, ResourceId? Owner, ProviderResourceReconcileState State,
    ReadOnlyMemory<byte> Document);
