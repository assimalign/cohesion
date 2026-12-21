using System.Globalization;
using Assimalign.Cohesion.Database.Types;

using ErrorMessages = Assimalign.Cohesion.Database.Sql.Schema.Internal.SqlMigrationLoweringErrorMessages;

// Deviates from the repo RootNamespace rule per shared-source design: the schema package and SDK compile the same migration rules.
namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal static partial class SqlMigrationLowering
{
    internal static void RefuseUnsupportedColumn(CompiledSchemaColumn column)
    {
        if (column.Type is DatabaseType.Vector or DatabaseType.Geometry or DatabaseType.Geography or DatabaseType.Array)
        {
            string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.StatementRendererTypeNameDatabase2, column.Name, column.Type);
            throw new DatabaseException(message, [new Diagnostic { Code = "CS05057", Message = message, Severity = DiagnosticSeverity.Error }]);
        }
    }
}
