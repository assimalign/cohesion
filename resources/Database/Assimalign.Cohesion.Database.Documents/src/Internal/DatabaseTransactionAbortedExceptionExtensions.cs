using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Database owns the exception; Documents owns the conflict messages. Each names what the other
// transaction changed, under the one code CD04102.
internal static partial class DatabaseTransactionAbortedExceptionExtensions
{
    private const string conflictCode = "CD04102";
    private static readonly string _documentConflict = ErrorMessages.DocumentWriteConflict;
    private static readonly string _collectionChanged = ErrorMessages.CollectionChanged;
    private static readonly string _documentsChanged = ErrorMessages.CollectionDocumentsChanged;
    private static readonly string _indexesChanged = ErrorMessages.CollectionIndexesChanged;

    extension(DatabaseTransactionAbortedException)
    {
        // Only this file creates the code. An abort by the kernel is CD04101.
        internal static bool IsWriteConflict(Exception error)
            => error is DatabaseTransactionAbortedException { Diagnostics: [{ Code: conflictCode }, ..] };

        internal static void ThrowDocumentConflict(string collection, DocumentId id)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _documentConflict, id, collection));

        internal static void ThrowCollectionChanged(string collection)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _collectionChanged, collection));

        internal static void ThrowDocumentsChanged(string collection)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _documentsChanged, collection));

        internal static void ThrowIndexesChanged(string collection)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _indexesChanged, collection));
    }

    private static DatabaseTransactionAbortedException Create(string message)
        => new(message, [new Diagnostic { Code = conflictCode, Message = message, Severity = DiagnosticSeverity.Error }]);
}
