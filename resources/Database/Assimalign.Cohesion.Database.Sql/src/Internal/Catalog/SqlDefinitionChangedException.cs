using System.Globalization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A definition or grant the statement was planned with is no longer current.
/// </summary>
/// <remarks>
/// The session plans the same statement again. Every handler on the way lets this exception
/// through before it releases a grant, because the next attempt keeps the grants.
/// </remarks>
internal sealed class SqlDefinitionChangedException : DatabaseTransactionAbortedException
{
    internal SqlDefinitionChangedException(SqlCatalogTable table)
        : this(string.Format(CultureInfo.CurrentCulture, ErrorMessages.StatementTableChanged, table.Schema, table.Name)) { }

    internal SqlDefinitionChangedException(string message, string code = "CS04006")
        : base(message, [new Diagnostic { Code = code, Severity = DiagnosticSeverity.Error, Message = message }]) { }
}
