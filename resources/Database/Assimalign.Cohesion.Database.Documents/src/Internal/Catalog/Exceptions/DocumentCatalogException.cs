using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Storage;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Carries the diagnostic used for a catalog refusal at the database boundary.
/// </summary>
internal sealed class DocumentCatalogException : Exception
{
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    // User errors retain their identity across the engine boundary without parsing message text.
    internal string Code { get; }
    internal bool IsFormatRefusal { get; init; }
    internal PageId? PageId { get; init; }
    internal int? SlotIndex { get; init; }

    internal DocumentCatalogException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Diagnostics = Array.AsReadOnly<Diagnostic>([new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
        }]);
    }
}
