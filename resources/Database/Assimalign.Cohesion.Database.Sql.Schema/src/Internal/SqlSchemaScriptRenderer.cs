using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;
using Operation = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperation;

using static Assimalign.Cohesion.Database.Sql.Schema.Internal.SqlMigrationLowering;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

/// <summary>
/// Renders the forward DDL used by both SDK migration files and receipt-backed schema scripts.
/// </summary>
internal static class SqlSchemaScriptRenderer
{
    internal static void Render(SqlCompiledSchema? current, SqlSchemaMigrationPlan plan, Action<Operation, string>? emit)
    {
        var statements = new List<(Operation Operation, string Sql)>();
        foreach (var op in plan.Operations)
        {
            bool dropsKey = SqlSchemaScriptOrder.DropsPrimaryKey(current, op);
            try
            {
                if (op.Kind == Kind.AlterColumn)
                {
                    RenderAlterColumns(op, (step, sql, _) => statements.Add((step, sql)),
                        SqlMigrationDefaultLiteral.CanonicalDefault);
                }
                else { statements.Add((op, Statement(op, dropsKey))); }
            }
            catch (Exception error) when (error is DatabaseException or ArgumentException or NotSupportedException)
            {
                string subject = op.ParentName is null ? op.ObjectName : $"{op.ParentName}.{op.ObjectName}";
                string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.MigrationScriptGeneratorRenderFailure,
                    dropsKey ? ErrorMessages.PrimaryKeyDropStep : op.Kind.ToString(), subject, error.Message);
                throw new SqlSchemaMigrationException(message, error is DatabaseException failure
                    ? failure.Diagnostics
                    : [new Diagnostic { Code = "CS03105", Message = message, Severity = DiagnosticSeverity.Error }], error);
            }
        }
        if (emit is null) { return; }
        foreach (var statement in statements) { emit(statement.Operation, statement.Sql); }
    }

    private static string Statement(Operation op, bool dropsKey)
    {
        string name = Identifier(op.ObjectName);
        string table = QualifiedTable(op.ParentName ?? op.ObjectName, op.SchemaName);
        switch (op.Kind)
        {
            case Kind.AddSchema:
                return $"CREATE SCHEMA {name};";
            case Kind.DropSchema:
                return $"DROP SCHEMA {name} RESTRICT;";
            case Kind.AddDomain:
                SqlTypeResolution.ValidateDomainName(op.ObjectName);
                var type = op.Domain!;
                return $"CREATE DOMAIN {name} AS {TypeName(new CompiledSchemaColumn(type.Name, type.StorageType,
                    true, Precision: type.Precision, Scale: type.Scale))};";
            case Kind.DropDomain:
                return $"DROP DOMAIN {name};";
            case Kind.AddTable:
                var create = new StringBuilder($"CREATE TABLE {table} (");
                var definition = op.Table!;
                for (int i = 0; i < definition.Columns.Count; i++)
                {
                    if (i > 0) { create.Append(", "); }
                    var column = definition.Columns[i];
                    if (definition.PrimaryKey?.Columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase) == true)
                    { column = column with { IsNullable = false }; }
                    WriteColumn(create, column);
                }
                if (definition.PrimaryKey is { } key) { create.Append(", ").Append(PrimaryKey(key)); }
                return create.Append(");").ToString();
            case Kind.DropTable:
                return $"DROP TABLE {table};";
            case Kind.AlterTable:
                return $"ALTER TABLE {table} ADD {PrimaryKey(op.Table!.PrimaryKey!)};";
            case Kind.AddColumn:
                if (!op.Column!.IsNullable && SqlMigrationDefaultLiteral.CanonicalDefault(op.Column.DefaultLiteral) is null)
                {
                    throw InvalidDefinition("CS03105", string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.ScriptColumnBackfill, op.ParentName, op.ObjectName));
                }
                var add = new StringBuilder($"ALTER TABLE {table} ADD COLUMN ");
                WriteColumn(add, op.Column);
                return add.Append(';').ToString();
            case Kind.DropColumn:
                return $"ALTER TABLE {table} DROP COLUMN {name};";
            case Kind.AddIndex:
                var index = op.Index!;
                if (index.Method == CompiledSchemaIndexMethod.FullText)
                {
                    return $"CREATE INDEX {name} ON {table} USING FULLTEXT ({Columns(index.Columns)}) " +
                        $"WITH (config = '{index.FullTextConfiguration}');";
                }
                var columns = new StringBuilder();
                for (int i = 0; i < index.Columns.Count; i++)
                {
                    if (i > 0) { columns.Append(", "); }
                    columns.Append(Identifier(index.Columns[i])).Append(index.KeyOrders[i] switch
                    {
                        CompiledSchemaIndexKeyOrder.AscendingNullsLast => " NULLS LAST",
                        CompiledSchemaIndexKeyOrder.DescendingNullsLast => " DESC",
                        CompiledSchemaIndexKeyOrder.DescendingNullsFirst => " DESC NULLS FIRST",
                        _ => "",
                    });
                }
                string include = index.IncludedColumns.Count == 0 ? "" : $" INCLUDE ({Columns(index.IncludedColumns)})";
                string where = index.Predicate is null ? "" : $" WHERE {Scalar(index.Name, index.Predicate)}";
                return $"CREATE {(index.IsUnique ? "UNIQUE " : "")}INDEX {name} ON {table} ({columns}){include}{where};";
            case Kind.DropIndex:
                // The engine refuses DROP INDEX on a primary key's index and drops the key as a constraint.
                return dropsKey ? $"ALTER TABLE {table} DROP CONSTRAINT {name};" : $"DROP INDEX {name} ON {table};";
            case Kind.AddConstraint:
                var constraint = op.Constraint!;
                string prefix = $"ALTER TABLE {table} ADD CONSTRAINT {name} ";
                return constraint.Kind == CompiledSchemaConstraintKind.Check
                    ? $"{prefix}CHECK ({Scalar(constraint.Name, constraint.Expression!.CanonicalText)});"
                    : $"{prefix}FOREIGN KEY ({Columns(constraint.Columns)}) REFERENCES {QualifiedTable(constraint.ReferencedObject!, constraint.ReferencedSchema!)} " +
                        $"({Columns(constraint.ReferencedColumns)}) ON DELETE {ActionSql(constraint.OnDelete)} ON UPDATE {ActionSql(constraint.OnUpdate)};";
            case Kind.DropConstraint:
                return $"ALTER TABLE {table} DROP CONSTRAINT {name};";
            default:
                throw InvalidDefinition("CS03106", op.Kind.ToString());
        }
    }

    private static void WriteColumn(StringBuilder builder, CompiledSchemaColumn column)
    {
        ResolveColumnType(column, out _);
        AppendColumn(builder, column, SqlMigrationDefaultLiteral.CanonicalDefault);
    }

    private static string PrimaryKey(CompiledSchemaKey key)
        => $"CONSTRAINT {Identifier(key.Name)} PRIMARY KEY ({Columns(key.Columns)})";

    private static string Columns(IReadOnlyList<string> columns) => string.Join(", ", columns.Select(Identifier));

    private static string ActionSql(CompiledSchemaReferentialAction action) => action switch
    {
        CompiledSchemaReferentialAction.NoAction => "NO ACTION",
        CompiledSchemaReferentialAction.Restrict => "RESTRICT",
        CompiledSchemaReferentialAction.Cascade => "CASCADE",
        CompiledSchemaReferentialAction.SetNull => "SET NULL",
        CompiledSchemaReferentialAction.SetDefault => "SET DEFAULT",
        _ => throw InvalidDefinition("CS03106", action.ToString()),
    };

    private static string Scalar(string name, string text)
    {
        var expression = SqlScalarExpressionReader.ParseDeclaration(text, out var error);
        if (expression is null)
        {
            throw InvalidDefinition(error?.Code ?? "CS03059", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ScriptInvalidExpression, name, error?.Message));
        }
        foreach (var node in SqlPersistedExpressionWalk.Nodes(expression)) { SqlMigrationDefaultBindings.RefusePersistedNode(node); }
        string rendered = SqlExpressionRenderer.Render(expression);
        if (SqlScalarExpressionReader.ParseAtCeiling(rendered, out error) is not { } parsed ||
            !string.Equals(SqlExpressionRenderer.Render(parsed), rendered, StringComparison.Ordinal))
        {
            throw InvalidDefinition("CS05060", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ScriptInvalidExpression, name, error?.Message));
        }
        return rendered;
    }
}
