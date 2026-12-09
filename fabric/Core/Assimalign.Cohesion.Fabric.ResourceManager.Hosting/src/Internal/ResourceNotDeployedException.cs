using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceNotDeployedException : KeyNotFoundException
{
    internal ResourceNotDeployedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
