using System;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlSchemaMigrationExceptionExtensions
{
    extension(SqlSchemaMigrationException)
    {
        internal static SqlSchemaMigrationException Create(string code, string message, Exception? cause = null)
            => new(message, cause is DatabaseException failure
                ? failure.Diagnostics
                : [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }], cause);
    }
}
