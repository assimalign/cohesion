using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric;

using Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// The typed desired resources and their apply prerequisites for one tenant or application.
/// </summary>
[JsonConverter(typeof(ResourceModelJsonConverter))]
public sealed class ResourceModel
{
    /// <summary>
    /// Creates a model from the resource definitions owned by a tenant or application.
    /// </summary>
    /// <param name="scope">The owner of the definitions.</param>
    /// <param name="entries">The resource definitions. The model keeps a copy of the list.</param>
    public ResourceModel(ResourceScope scope, IReadOnlyList<ResourceDefinition> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.GetPath(), nameof(scope));
        ArgumentNullException.ThrowIfNull(entries);
        Scope = scope;
        Definitions = Array.AsReadOnly<ResourceDefinition>([.. entries]);
    }

    /// <summary>
    /// Gets the owner of this manifest.
    /// </summary>
    public ResourceScope Scope { get; }

    /// <summary>
    /// Gets the resource definitions in this scope.
    /// </summary>
    public IReadOnlyList<ResourceDefinition> Definitions { get; }
}
