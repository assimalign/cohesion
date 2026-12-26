using System.Collections.Generic;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Language.Internal;

/// <summary>
/// One diagnostic of a statement and the one reported before it. A report never changes, so a
/// reader walks the chain without a lock while an analyzer adds to it.
/// </summary>
internal sealed class DiagnosticReport
{
    public DiagnosticReport(Diagnostic diagnostic, DiagnosticReport? previous)
    {
        Diagnostic = diagnostic;
        Previous = previous;
    }

    public Diagnostic Diagnostic { get; }

    public DiagnosticReport? Previous { get; }

    /// <summary>
    /// Gets or sets the ordered diagnostics of the chain that ends here, once somebody read them.
    /// </summary>
    public IReadOnlyList<Diagnostic>? Ordered { get; set; }
}
