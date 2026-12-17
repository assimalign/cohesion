using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// Represents errors that occur during database operations.
/// </summary>
public class DatabaseException : Exception
{
    /// <summary>Gets the nonempty list of coded diagnostics, ordered by source offset.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>Initializes a database failure with its complete structured diagnostics.</summary>
    /// <param name="message">The error message, without a diagnostic code prefix.</param>
    /// <param name="diagnostics">The diagnostics, copied and ordered by start offset; unlocated diagnostics follow located ones.</param>
    /// <param name="innerException">The underlying cause, or null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="diagnostics"/> is null.</exception>
    /// <exception cref="ArgumentException">The collection is empty or contains a diagnostic without a code.</exception>
    public DatabaseException(string message, IEnumerable<Diagnostic> diagnostics, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var ordered = diagnostics.OrderBy(diagnostic => diagnostic?.Start is null).ThenBy(diagnostic => diagnostic?.Start).ToArray();
        if (ordered.Length == 0 || Array.Exists(ordered, diagnostic => string.IsNullOrWhiteSpace(diagnostic?.Code)))
        {
            throw new ArgumentException(ErrorMessages.CodedDiagnosticsRequired, nameof(diagnostics));
        }
        Diagnostics = Array.AsReadOnly(ordered);
    }

    internal static DatabaseException CreateRootFailure(string code, string message)
        => new(message, [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }]);
}
