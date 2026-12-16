using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Reserved virtual relations and their typed, ordered column contracts.</summary>
internal static class SqlSystemViews
{
    private static readonly SqlSystemViewDefinition[] _views =
    [
        Iso("VIEWS", Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("VIEW_DEFINITION"), Text("CHECK_OPTION"), Text("IS_UPDATABLE")),
        Iso("TABLES", Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("TABLE_TYPE")),
        Iso("SEQUENCES", Text("SEQUENCE_CATALOG"), Text("SEQUENCE_SCHEMA"), Text("SEQUENCE_NAME"), Text("DATA_TYPE"),
            Number("NUMERIC_PRECISION"), Number("NUMERIC_PRECISION_RADIX"), Number("NUMERIC_SCALE"), Text("START_VALUE"),
            Text("MINIMUM_VALUE"), Text("MAXIMUM_VALUE"), Text("INCREMENT"), Text("CYCLE_OPTION")),
        Iso("SCHEMATA", Text("CATALOG_NAME"), Text("SCHEMA_NAME"), Text("SCHEMA_OWNER", true),
            Text("DEFAULT_CHARACTER_SET_CATALOG", true), Text("DEFAULT_CHARACTER_SET_SCHEMA", true),
            Text("DEFAULT_CHARACTER_SET_NAME", true), Text("SQL_PATH", true)),
        Iso("COLUMNS", Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("COLUMN_NAME"),
            Number("ORDINAL_POSITION"), Text("COLUMN_DEFAULT", true), Text("IS_NULLABLE"), Text("DATA_TYPE"),
            Number("CHARACTER_MAXIMUM_LENGTH", true), Number("CHARACTER_OCTET_LENGTH", true),
            Number("NUMERIC_PRECISION", true), Number("NUMERIC_PRECISION_RADIX", true),
            Number("NUMERIC_SCALE", true), Number("DATETIME_PRECISION", true),
            Text("IS_IDENTITY"), Text("IDENTITY_GENERATION", true), Text("IDENTITY_START", true),
            Text("IDENTITY_INCREMENT", true), Text("IDENTITY_MAXIMUM", true), Text("IDENTITY_MINIMUM", true), Text("IDENTITY_CYCLE", true),
            Text("IS_GENERATED"), Text("GENERATION_EXPRESSION", true), Text("DTD_IDENTIFIER")),
        Iso("ELEMENT_TYPES", Text("OBJECT_CATALOG"), Text("OBJECT_SCHEMA"), Text("OBJECT_NAME"), Text("OBJECT_TYPE"),
            Text("COLLECTION_TYPE_IDENTIFIER"), Text("DATA_TYPE"), Number("CHARACTER_MAXIMUM_LENGTH", true),
            Number("CHARACTER_OCTET_LENGTH", true), Number("NUMERIC_PRECISION", true), Number("NUMERIC_PRECISION_RADIX", true),
            Number("NUMERIC_SCALE", true), Number("DATETIME_PRECISION", true), Text("DTD_IDENTIFIER")),
        Iso("TABLE_CONSTRAINTS", Text("CONSTRAINT_CATALOG"), Text("CONSTRAINT_SCHEMA"), Text("CONSTRAINT_NAME"),
            Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("CONSTRAINT_TYPE"),
            Text("IS_DEFERRABLE"), Text("INITIALLY_DEFERRED")),
        Iso("KEY_COLUMN_USAGE", Text("CONSTRAINT_CATALOG"), Text("CONSTRAINT_SCHEMA"), Text("CONSTRAINT_NAME"),
            Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("COLUMN_NAME"), Number("ORDINAL_POSITION")),
        Iso("REFERENTIAL_CONSTRAINTS", Text("CONSTRAINT_CATALOG"), Text("CONSTRAINT_SCHEMA"), Text("CONSTRAINT_NAME"),
            Text("UNIQUE_CONSTRAINT_CATALOG", true), Text("UNIQUE_CONSTRAINT_SCHEMA", true), Text("UNIQUE_CONSTRAINT_NAME", true),
            Text("MATCH_OPTION"), Text("UPDATE_RULE"), Text("DELETE_RULE")),
        Iso("CHECK_CONSTRAINTS", Text("CONSTRAINT_CATALOG"), Text("CONSTRAINT_SCHEMA"), Text("CONSTRAINT_NAME"), Text("CHECK_CLAUSE")),
        Iso("INDEXES", Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("INDEX_NAME"),
            Text("COLUMN_NAME"), Number("ORDINAL_POSITION"), Text("IS_UNIQUE"), Text("IS_PRIMARY_KEY"), Text("PREDICATE", true), Text("DIRECTION", true), Text("NULL_PLACEMENT", true)),
        Cohesion("INDEXES", Text("TABLE_CATALOG"), Text("TABLE_SCHEMA"), Text("TABLE_NAME"), Text("INDEX_NAME"),
            Text("COLUMN_NAME"), Number("ORDINAL_POSITION"), Text("IS_UNIQUE"), Text("IS_PRIMARY_KEY"), Text("PREDICATE", true), Text("DIRECTION", true), Text("NULL_PLACEMENT", true)),
        Cohesion("OBJECT_OWNERSHIP", Text("TABLE_CATALOG"), Text("TABLE_SCHEMA", true), Text("TABLE_NAME", true),
            Text("OBJECT_TYPE"), Text("OBJECT_NAME"), Text("OWNER"), Text("OWNING_SCHEMA", true)),
        // Native overloads, database-local SQL overloads, then the special forms.
        Cohesion(FunctionsView, Text("FUNCTION_NAME"), Text("FUNCTION_KIND"), Text("PARAMETER_TYPES", true),
            Number("PARAMETER_COUNT", true), Text("RETURN_TYPE", true), Text("VOLATILITY", true), Text("NULL_BEHAVIOR", true),
            Text("IS_BUILT_IN"), Text("IS_SQL_DEFINED"), Text("OWNER", true), Text("OWNING_SCHEMA", true)),
        Cohesion("TYPES", Text("TYPE_NAME"), Text("BASE_TYPE"), Text("IS_DOMAIN"), Text("IS_SQL_DEFINED"),
            Text("OWNER", true), Text("OWNING_SCHEMA", true), Text("ALIASES", true)),
        Cohesion("ENUM_LABELS", Text("TYPE_NAME"), Text("LABEL"), Number("POSITION"),
            Text("OWNER"), Text("OWNING_SCHEMA", true)),
        Cohesion("DOMAINS", Text("DOMAIN_NAME"), Text("BASE_TYPE"), Text("IS_SQL_DEFINED"),
            Text("OWNER", true), Text("OWNING_SCHEMA", true)),
    ];

    /// <summary>The name of <c>COHESION_SCHEMA.FUNCTIONS</c>, the engine's function catalog as rows.</summary>
    internal const string FunctionsView = "FUNCTIONS";

    internal static IReadOnlyList<SqlSystemViewDefinition> Relations { get; } = Array.AsReadOnly(_views);

    internal static SqlSystemViewDefinition? Find(SqlTableReference reference)
    {
        foreach (var view in _views)
        {
            if (string.Equals(view.Schema, reference.SchemaName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(view.Name, reference.TableName, StringComparison.OrdinalIgnoreCase))
            {
                return view;
            }
        }

        return null;
    }

    // Validate before ordinary table lookup, IF [NOT] EXISTS shortcuts, or the
    // session's transaction-mode check so every supported mutation has one diagnostic.
    internal static void EnsureReadOnly(SqlQueryExpression expression)
    {
        if (expression is SqlDropSequenceExpression sequences)
        {
            foreach (var name in sequences.Sequences)
            {
                if (name.SchemaName is { } schema && SqlNamespaces.IsReserved(schema))
                { throw new SqlPlanningException("CS04021", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SystemNamespaceReadOnly, schema), expression.Location); }
            }
        }
        string? namespaceTarget = expression switch
        {
            SqlCreateSchemaExpression create => create.Name,
            SqlDropSchemaExpression drop => drop.Name,
            SqlCreateTableExpression create => create.Table.SchemaName,
            SqlCreateTableAsExpression create => create.Table.SchemaName,
            SqlCreateViewExpression create => create.View.SchemaName,
            SqlCreateSequenceExpression create => create.Sequence.SchemaName,
            SqlAlterSequenceExpression alter => alter.Sequence.SchemaName,
            _ => null,
        };
        SqlTableReference? target = expression switch
        {
            SqlCreateViewExpression create => create.View,
            SqlDropViewExpression drop => drop.View,
            SqlInsertExpression insert => insert.Table,
            SqlMergeExpression merge => merge.Table,
            SqlUpdateExpression update => update.Table,
            SqlDeleteExpression delete => delete.Table,
            SqlCreateTableExpression create => create.Table,
            SqlCreateTableAsExpression create => create.Table,
            SqlDropTableExpression drop => drop.Table,
            SqlAlterTableExpression alter => alter.Table,
            SqlCreateIndexExpression create => create.Table,
            SqlDropIndexExpression drop => drop.Table,
            _ => null,
        };

        if (target is not null && Find(target) is { } view)
        {
            throw new SqlPlanningException("CS04021", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutorExecuteRenameAsyncSqlPlanning, view.Schema, view.Name), expression.Location);
        }
        if (namespaceTarget is not null && SqlNamespaces.IsReserved(namespaceTarget))
        {
            throw new SqlPlanningException("CS04021", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.SystemNamespaceReadOnly, namespaceTarget), expression.Location);
        }
    }

    private static SqlSystemViewDefinition Iso(string name, params SqlCatalogColumn[] columns)
        => new("INFORMATION_SCHEMA", name, Array.AsReadOnly(columns));

    private static SqlSystemViewDefinition Cohesion(string name, params SqlCatalogColumn[] columns)
        => new("COHESION_SCHEMA", name, Array.AsReadOnly(columns));

    private static SqlCatalogColumn Text(string name, bool nullable = false)
        => new(name, new DatabaseTypeInfo(DatabaseType.String), nullable);

    private static SqlCatalogColumn Number(string name, bool nullable = false)
        => new(name, new DatabaseTypeInfo(DatabaseType.Int64), nullable);
}
