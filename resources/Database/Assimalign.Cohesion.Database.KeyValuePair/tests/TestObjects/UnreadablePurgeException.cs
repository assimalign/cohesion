using System;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// A purge failure whose message cannot be read. Storage reads the failure message
/// before latching its offline exception, so taking the storage offline throws the second fault.
/// </summary>
internal sealed class UnreadablePurgeException : InvalidOperationException
{
    private readonly Exception _secondFault;

    internal UnreadablePurgeException(Exception secondFault)
    {
        _secondFault = secondFault;
    }

    public override string Message => throw _secondFault;
}
