using System.Globalization;
using Assimalign.Cohesion.Database.Types;

using ErrorMessages = Assimalign.Cohesion.Database.Sql.Schema.Internal.SqlMigrationLoweringErrorMessages;

// Deviates from the repo RootNamespace rule per shared-source design: the engine and SDK compile the same migration rules.
namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal static partial class SqlMigrationLowering
{
    private static void RefuseVectorColumn(CompiledSchemaColumn column)
    {
        if (column.Type == DatabaseType.Vector)
        {
            string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.StatementRendererTypeNameDatabase2, column.Name, column.Type);
            throw new DatabaseException(message, [new Diagnostic { Code = "CS05057", Message = message, Severity = DiagnosticSeverity.Error }]);
        }
    }
}
