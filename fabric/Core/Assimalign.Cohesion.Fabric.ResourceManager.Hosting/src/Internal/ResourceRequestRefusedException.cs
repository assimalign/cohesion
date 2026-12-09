using System;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceRequestRefusedException : InvalidOperationException
{
    internal ResourceRequestRefusedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
