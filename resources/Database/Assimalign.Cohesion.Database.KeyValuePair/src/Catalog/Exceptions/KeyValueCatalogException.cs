using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Catalog;

/// <summary>
/// Thrown when a key-value catalog operation fails: a malformed persisted record,
/// or an invalid metadata write.
/// </summary>
public sealed class KeyValueCatalogException : DatabaseException
{
    internal KeyValueCatalogException(string code, string message, Exception? innerException = null)
        : base(message, [new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
        }], innerException) { }
}
