using System;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

// Marks malformed data at the request-reading boundary.
internal sealed class ResourceDocumentInvalidException : Exception
{
    internal ResourceDocumentInvalidException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
