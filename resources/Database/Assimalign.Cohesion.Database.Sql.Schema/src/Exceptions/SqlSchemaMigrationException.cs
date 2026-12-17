using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>Represents a migration planning or application failure.</summary>
public sealed class SqlSchemaMigrationException : DatabaseException
{
    /// <summary>Initializes a migration failure with its structured diagnostics.</summary>
    /// <param name="message">The failure message.</param>
    /// <param name="diagnostics">The coded diagnostics for the failed migration.</param>
    /// <param name="innerException">The underlying cause, or null.</param>
    public SqlSchemaMigrationException(string message, IEnumerable<Diagnostic> diagnostics, Exception? innerException = null)
        : base(message, diagnostics, innerException)
    {
    }
}
