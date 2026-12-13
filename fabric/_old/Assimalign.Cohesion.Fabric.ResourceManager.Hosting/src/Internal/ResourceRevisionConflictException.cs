using System;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceRevisionConflictException : InvalidOperationException
{
    internal ResourceRevisionConflictException() : base(ResourceManagerErrorMessages.RevisionChanged)
    {
    }
}
