using System;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Reports that the changes of a context were not stored. Each database adds what its own errors mean.
/// </summary>
internal sealed partial class SaveException : OrmException
{
    public SaveException(OrmErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }
}
