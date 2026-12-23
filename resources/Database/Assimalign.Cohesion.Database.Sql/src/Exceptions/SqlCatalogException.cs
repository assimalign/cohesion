using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// Represents relational catalog violations: duplicate or missing tables and
/// columns, and malformed persisted catalog records.
/// </summary>
public sealed class SqlCatalogException : DatabaseException
{
    internal SqlCatalogException(string message, IReadOnlyList<Diagnostic> diagnostics, Exception innerException)
        : base(message, diagnostics, innerException) { }

    internal SqlCatalogException(string code, string message, Exception? innerException = null, Diagnostic? location = null)
        : base(message, [new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
            Location = location?.Location,
            Start = location?.Start,
            End = location?.End,
            Line = location?.Line ?? 1,
        }], innerException)
    {
    }
}
