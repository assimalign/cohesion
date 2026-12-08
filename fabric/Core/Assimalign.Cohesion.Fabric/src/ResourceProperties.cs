using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The base class of a resource's desired properties. Each resource type derives its own properties class
/// from it.
/// </summary>
public abstract class ResourceProperties : IResourceProperties
{

    ReadOnlyMemory<byte> IResourceProperties.Spec { get; }

    internal ResourceProperties Detach() => (ResourceProperties)MemberwiseClone();
}