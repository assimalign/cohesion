using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// The root owns the exception; this model owns its failure conditions and resource messages.
internal static partial class DatabaseExceptionExtensions
{
    extension(DatabaseException)
    {
        internal static DatabaseException CreateDocumentsFailure(string code, string message)
            => new(message, [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }]);

        internal static DatabaseException InvalidDocumentContent(Exception error)
            => new(error.Message, [new Diagnostic { Code = "CD02008", Message = error.Message, Severity = DiagnosticSeverity.Error }], error);
    }
}
