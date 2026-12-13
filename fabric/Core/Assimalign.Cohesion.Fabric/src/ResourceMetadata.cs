using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Holds the case-sensitive string annotations on a resource.
/// </summary>
public sealed class ResourceMetadata : Dictionary<string, string>
{
    /// <summary>
    /// Creates an empty collection of annotations.
    /// </summary>
    public ResourceMetadata() : base(StringComparer.Ordinal) { }

    internal ResourceMetadata(ResourceMetadata source) : base(source, StringComparer.Ordinal) { }
}
