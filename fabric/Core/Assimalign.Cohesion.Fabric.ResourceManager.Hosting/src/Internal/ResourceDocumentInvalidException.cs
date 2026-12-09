using System;
using System.IO;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

// Marks InvalidDataException at the request-reading boundary only.
internal sealed class ResourceDocumentInvalidException : Exception
{
    internal ResourceDocumentInvalidException(string message, InvalidDataException? innerException = null)
        : base(message, innerException)
    {
    }
}
