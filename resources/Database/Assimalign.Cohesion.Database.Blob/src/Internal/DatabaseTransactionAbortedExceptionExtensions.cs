using System.Globalization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Blob.Internal;

// Database owns the exception; Blob owns the conflict messages. Each names what the other
// transaction changed, under the one code CB04002.
internal static partial class DatabaseTransactionAbortedExceptionExtensions
{
    private static readonly string _blobConflict = ErrorMessages.BlobWriteConflict;
    private static readonly string _containerChanged = ErrorMessages.ContainerChanged;
    private static readonly string _blobsChanged = ErrorMessages.ContainerBlobsChanged;
    private static readonly string _containersChanged = ErrorMessages.ContainersChanged;

    extension(DatabaseTransactionAbortedException)
    {
        internal static void ThrowBlobConflict(string container, string name)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _blobConflict, name, container));

        internal static void ThrowContainerChanged(string container)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _containerChanged, container));

        internal static void ThrowBlobsChanged(string container)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _blobsChanged, container));

        internal static void ThrowContainersChanged(string database)
            => throw Create(string.Format(CultureInfo.CurrentCulture, _containersChanged, database));
    }

    private static DatabaseTransactionAbortedException Create(string message)
        => new(message, [new Diagnostic { Code = "CB04002", Message = message, Severity = DiagnosticSeverity.Error }]);
}
