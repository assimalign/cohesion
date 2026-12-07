using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class ResourceProperties : IResourceProperties
{


    ReadOnlyMemory<byte> IResourceProperties.Spec { get; }

    internal ResourceProperties Detach() => (ResourceProperties)MemberwiseClone();
}