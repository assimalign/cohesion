using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per design decision: each client compiles
// this stateless snapshot algorithm in its owning namespace; no instances cross assemblies.
namespace Assimalign.Cohesion.Database.Client.Internal;

internal static class ClientDiagnostics
{
    internal static IReadOnlyList<Diagnostic> Decode(IReadOnlyList<ProtocolDiagnostic> entries)
    {
        if (entries.Count == 0) { return []; }

        var diagnostics = new Diagnostic[entries.Count];
        for (int index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            diagnostics[index] = new Diagnostic
            {
                Code = entry.Code,
                Message = entry.Message,
                Severity = entry.Severity == ProtocolDiagnosticSeverity.Warning
                    ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error,
                Start = entry.Start,
                End = entry.End,
                Line = entry.Line,
                Location = entry.Start.HasValue ? DiagnosticLocation.Absolute : null,
            };
        }
        return diagnostics;
    }

    internal static IReadOnlyList<Diagnostic> Snapshot(IEnumerable<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        return Array.AsReadOnly(diagnostics.OrderBy(diagnostic => diagnostic.Start is null)
            .ThenBy(diagnostic => diagnostic.Start).ToArray());
    }
}
