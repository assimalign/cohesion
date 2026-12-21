using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

/// <summary>Compare standalone exports with the portable renderer, accounting for the export dialect.</summary>
internal static class MigrationSql
{
    internal static List<string> Render(SqlCompiledSchema? current, SqlCompiledSchema desired, bool export = true)
    {
        var statements = new List<string>();
        try
        {
            SqlSchemaMigrationPlanner.PlanForScript(current, desired, (operation, text) =>
                statements.Add(export ? ExportSyntax(operation, text) : text));
        }
        catch (SqlSchemaMigrationException error) when (error.InnerException is SqlSchemaMigrationException cause)
        {
            // Compare the precise lowering diagnostic before the script renderer adds object context.
            ExceptionDispatchInfo.Throw(cause);
        }
        return statements;
    }

    private static string ExportSyntax(SqlSchemaMigrationOperation operation, string sql)
    {
        switch (operation.Kind)
        {
            case SqlSchemaMigrationOperationKind.AddTable:
                // SDK files use guarded CREATE and spell a single-column key inline.
                var table = operation.Table!;
                var builder = new StringBuilder("CREATE TABLE IF NOT EXISTS ")
                    .Append(SqlMigrationLowering.QualifiedTable(table.Name)).Append(" (");
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    if (i > 0) { builder.Append(", "); }
                    SqlMigrationLowering.AppendColumn(builder, table.Columns[i], SqlMigrationDefaultLiteral.CanonicalDefault, table.PrimaryKey);
                }
                return builder.Append(");").ToString();
            case SqlSchemaMigrationOperationKind.AddIndex:
                return sql.Insert(sql.IndexOf("INDEX ", StringComparison.Ordinal) + "INDEX ".Length, "IF NOT EXISTS ");
            case SqlSchemaMigrationOperationKind.DropIndex:
                return sql.Insert("DROP INDEX ".Length, "IF EXISTS ");
            default:
                return sql;
        }
    }
}
