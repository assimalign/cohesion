using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Language;

/// <summary>
/// A parsed model statement with diagnostics that analyzers may add concurrently.
/// </summary>
public abstract class QueryStatement
{
    // The chain of reports, newest first. A statement without a diagnostic holds nothing for them.
    private DiagnosticReport? _newest;

    /// <summary>
    /// Initializes a statement without diagnostics.
    /// </summary>
    protected QueryStatement()
    {
    }

    /// <summary>
    /// Gets the root expression of this statement.
    /// </summary>
    public abstract QueryExpression Expression { get; }

    /// <summary>
    /// Gets the diagnostics ordered by severity, then by source end position. The list holds the
    /// diagnostics reported so far and never changes.
    /// </summary>
    public IReadOnlyList<Diagnostic> Diagnostics
    {
        get
        {
            var newest = Volatile.Read(ref _newest);
            return newest is null ? [] : newest.Ordered ??= Order(newest);
        }
    }

    /// <summary>
    /// Gets the first diagnostic of severity <see cref="DiagnosticSeverity.Error"/> in the order of
    /// <see cref="Diagnostics"/>, or null when the statement has no error and may be executed.
    /// </summary>
    public Diagnostic? FirstError
    {
        get
        {
            Diagnostic? first = null;
            for (var report = Volatile.Read(ref _newest); report is not null; report = report.Previous)
            {
                // A diagnostic without a position precedes the ones that have one.
                if (report.Diagnostic.Severity == DiagnosticSeverity.Error &&
                    (first is null || Comparer<int?>.Default.Compare(report.Diagnostic.End, first.End) < 0))
                {
                    first = report.Diagnostic;
                }
            }

            return first;
        }
    }

    /// <summary>
    /// Adds a diagnostic to the statement. Analyzers may call this concurrently.
    /// </summary>
    /// <param name="diagnostic">The diagnostic to report.</param>
    /// <exception cref="ArgumentNullException"><paramref name="diagnostic"/> is null.</exception>
    public void AddDiagnostic(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var newest = Volatile.Read(ref _newest);
        while (true)
        {
            var seen = Interlocked.CompareExchange(ref _newest, new DiagnosticReport(diagnostic, newest), newest);
            if (ReferenceEquals(seen, newest))
            {
                return;
            }

            newest = seen;
        }
    }

    private static ReadOnlyCollection<Diagnostic> Order(DiagnosticReport newest)
    {
        if (newest.Previous is null)
        {
            return Array.AsReadOnly<Diagnostic>([newest.Diagnostic]);
        }

        var reports = new List<Diagnostic>();
        for (DiagnosticReport? report = newest; report is not null; report = report.Previous)
        {
            reports.Add(report.Diagnostic);
        }

        return Array.AsReadOnly(
            reports.OrderBy(diagnostic => diagnostic.Severity).ThenBy(diagnostic => diagnostic.End).ToArray());
    }
}
