using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The base exception for errors reported by Fabric.
/// </summary>
public abstract class FabricException : Exception
{
    /// <summary>Initializes a Fabric exception.</summary>
    /// <param name="message">The message describing the error.</param>
    protected FabricException(string message) : base(message)
    {
    }
}
