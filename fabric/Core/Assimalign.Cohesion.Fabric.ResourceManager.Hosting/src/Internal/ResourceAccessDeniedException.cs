using System;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceAccessDeniedException : UnauthorizedAccessException
{
    internal ResourceAccessDeniedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
