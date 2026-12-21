using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// The engine refused a declared SQL script or failed to apply one of its statements.
/// </summary>
/// <remarks>
/// Script checks report CS03201 through CS03206. When a statement failure is wrapped,
/// <see cref="DatabaseException.Diagnostics"/> retains the original codes and source spans
/// and <see cref="System.Exception.InnerException"/> carries the cause. Earlier committed
/// statements keep their receipts and are skipped when the same script resumes.
/// </remarks>
public sealed class SqlScriptException : DatabaseException
{
    internal SqlScriptException(string code, string message, Location? location = null)
        : base(message, [new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
            Start = location?.Start,
            End = location?.End,
            Line = location?.StartLine ?? 1,
            Location = location is null ? null : DiagnosticLocation.Absolute,
        }])
    {
    }

    internal SqlScriptException(string message, DatabaseException cause)
        : base(message, cause.Diagnostics, cause)
    {
    }
}
