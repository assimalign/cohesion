using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Reports invalid graph metadata or a conflicting catalog definition.
/// </summary>
internal sealed class GraphCatalogException : Exception
{
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    // Only snapshot changes are retryable; caller errors and malformed records are distinct.
    internal bool IsConflict { get; init; }
    internal bool IsCallerError { get; init; }

    internal GraphCatalogException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Diagnostics = Array.AsReadOnly<Diagnostic>([new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
        }]);
    }
}
