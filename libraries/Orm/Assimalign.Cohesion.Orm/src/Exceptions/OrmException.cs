using System;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Reports that a database did not store the changes of a context.
/// </summary>
/// <remarks>
/// <see cref="Code"/> tells why, whichever database it is. The exception of the database itself is the
/// <see cref="Exception.InnerException"/> when there is one.
/// </remarks>
public abstract class OrmException : Exception
{
    /// <summary>
    /// Initializes an exception for a save that failed without an exception of the database.
    /// </summary>
    /// <param name="message">The text for a developer.</param>
    protected OrmException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes an exception for a save that the database refused.
    /// </summary>
    /// <param name="message">The text for a developer.</param>
    /// <param name="innerException">The exception of the database.</param>
    protected OrmException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Gets why the save failed.
    /// </summary>
    public OrmErrorCode Code { get; init; }
}
