using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Refuses to open a database whose data-storage format this engine cannot open:
/// a format marker other than the engine's own, or no catalog storage to carry
/// one (#1099; the engine has no upgrade path, upgrades are #1152). The message
/// is engine-authored and actionable — the database, the format found, the
/// format supported and the remedy — so the wire-protocol server forwards it to a
/// client whose startup names the database, where any other open failure stays
/// an opaque internal error.
/// </summary>
internal sealed class SqlDataStorageFormatException : DatabaseException
{
    internal SqlDataStorageFormatException(string message, string code, System.Exception? innerException = null)
        : base(message, [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }], innerException)
    {
    }
}
