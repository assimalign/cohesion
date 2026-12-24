using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A format or creation refusal with an actionable message for the connecting client.
/// </summary>
internal sealed class SqlDataStorageFormatException : DatabaseException
{
    internal bool CanResume { get; init; }

    internal SqlDataStorageFormatException(string message, string code, System.Exception? innerException = null)
        : base(message, [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }], innerException)
    {
    }
}
