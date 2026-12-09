using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

internal sealed class ResourceBindingReference : IResource
{
    internal ResourceBindingReference(ResourceId id)
    {
        Id = id;
    }

    public ResourceId Id { get; }
    public ResourceName Name => Id.Name;
    public ResourceCategory Category => Id.Category;
    public IDictionary<string, string> Metadata { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public IResourceProperties? Properties => null;
}
