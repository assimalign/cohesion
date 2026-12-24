using System;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Storage reads a failure's message before latching the offline error. Throwing
/// there interrupts the first recovery fence and exercises the engine's fallback.
/// </summary>
internal sealed class UnreadablePurgeException : InvalidOperationException
{
    private readonly Exception _secondFault;

    internal UnreadablePurgeException(Exception secondFault)
    {
        _secondFault = secondFault;
    }

    /// <inheritdoc />
    public override string Message => throw _secondFault;
}
