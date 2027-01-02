using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private DatabaseResult ExecuteSystemView(SqlSystemViewPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlPlan? retentionPlan = null, SqlDatabaseSession? spillOwner = null, SqlGroupPlan? hashInput = null)
    {
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        statement.Metrics.AccessPath = "system-view";
        return MaterializeSelect(Matches(), plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
            plan.IsDistinct, evaluator, plan.OrderByProjections, cancellationToken,
            incrementalDistinct: CanPipelinePlainDistinct(retentionPlan ?? plan), spillOwner: spillOwner, hashInput: hashInput);

        IEnumerable<object?[]> Matches()
        {
            foreach (var values in ReadSystemRelation(plan.View, statement, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                statement.Metrics.RecordsExamined++;
                if (evaluator.Matches(plan.Where, values)) { yield return values; }
            }
        }
    }

    private IEnumerable<object?[]> ReadSystemRelation(
        SqlSystemViewDefinition view, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var snapshot = statement.RequireCatalogSnapshot();
        return view.Schema == "COHESION_SCHEMA" ? view.Name switch
        {
            "USERS" => EnumerateUserRows(statement.AuthorizationSession
                ?? throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.AuthorizationSessionMissing),
                cancellationToken),
            "OBJECT_OWNERSHIP" => EnumerateOwnershipRows(snapshot, statement.DatabaseName, cancellationToken),
            SqlSystemViews.FunctionsView => EnumerateFunctionRows(_definitions.Functions.Catalog, snapshot),
            "TYPES" => EnumerateTypeRows(false, snapshot),
            "ENUM_LABELS" => EnumerateEnumLabels(snapshot),
            "DOMAINS" => EnumerateTypeRows(true, snapshot),
            _ => EnumerateSystemViewRows(view, statement, cancellationToken),
        } : EnumerateSystemViewRows(view, statement, cancellationToken);
    }

    private static IEnumerable<object?[]> EnumerateUserRows(SqlDatabaseSession session, CancellationToken cancellationToken)
    {
        session.RequireRole?.Invoke(DatabaseRole.Owner);
        var image = session.Database.Principals.Current;
        foreach (var entry in image.Entries.Values.OrderBy(item => item.Principal.Name.Value, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var principal = entry.Principal;
            var origin = principal.Origin;
            bool group = origin?.Kind == DatabasePrincipalOriginKind.ExternalGroup;
            yield return [principal.Name.Value, principal.Role.ToString().ToUpperInvariant(),
                origin is null ? "PASSWORD" : group ? "GROUP" : "SUBJECT", origin?.Issuer,
                group ? null : origin?.Value, group ? origin?.Value : null,
                image.Declared.Contains(principal.Name) ? "YES" : "NO"];
        }
    }

    private IEnumerable<object?[]> EnumerateSystemViewRows(
        SqlSystemViewDefinition view, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // Tables, columns, constraints, and indexes all come from the same
        // immutable catalog snapshot as the statement, including FK targets.
        var catalog = statement.RequireCatalogSnapshot();
        string database = statement.DatabaseName;
        if (view.Name == "SEQUENCES")
        {
            foreach (var sequence in catalog.Sequences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var options = sequence.Options;
                string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
                yield return [database, sequence.Schema, sequence.Name, SystemDataType(options.Type),
                    options.Type == DatabaseType.Int8 ? 8L : options.Type == DatabaseType.Int16 ? 16L : options.Type == DatabaseType.Int32 ? 32L : 64L,
                    2L, 0L, Text(options.Start), Text(options.Minimum), Text(options.Maximum), Text(options.Increment), options.Cycle ? "YES" : "NO"];
            }
            yield break;
        }
        if (view.Name == "SCHEMATA")
        {
            foreach (var schema in catalog.Namespaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // DatabaseObjectOwner describes compiled ownership, not an SQL principal.
                yield return [database, schema.Name, null, null, null, null, null];
            }
            yield break;
        }
        foreach (var stored in catalog.Views)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (view.Name)
            {
                case "TABLES": yield return [database, stored.Schema, stored.Name, "VIEW"]; break;
                case "VIEWS": yield return [database, stored.Schema, stored.Name, stored.Definition, "NONE", "NO"]; break;
                case "ELEMENT_TYPES":
                    foreach (var row in ElementRows(database, stored.Schema, stored.Name, "VIEW", stored.Columns)) { yield return row; }
                    break;
                case "COLUMNS":
                    for (int i = 0; i < stored.Columns.Count; i++)
                    {
                        var column = stored.Columns[i];
                        // PostgreSQL view attributes have no NOT NULL constraint (information_schema.sql:674-676).
                        yield return [database, stored.Schema, stored.Name, column.Name, (long)i + 1, null, "YES", SystemColumnDataType(column),
                            SystemCharacterMaximumLength(column.Type),
                            null, SystemNumericPrecision(column.Type), SystemNumericRadix(column.Type.Type), SystemNumericScale(column.Type),
                            SystemDateTimePrecision(column.Type.Type), "NO", null, null, null, null, null, null, "NEVER", null, ColumnIdentifier(i)];
                    }
                    break;
            }
        }
        if (view.Name == "VIEWS") { yield break; }
        foreach (var table in catalog.Tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (view.Name)
            {
                case "TABLES":
                    yield return [database, table.Schema, table.Name, "BASE TABLE"];
                    break;

                case "ELEMENT_TYPES":
                    foreach (var row in ElementRows(database, table.Schema, table.Name, "TABLE", table.Columns)) { yield return row; }
                    break;
                case "COLUMNS":
                    for (int ordinal = 0; ordinal < table.Columns.Count; ordinal++)
                    {
                        var column = table.Columns[ordinal];
                        var sequence = column.Identity is null ? null : catalog.Sequences.Find(sequence => sequence.IsIdentity && sequence.OwnerTableId == table.ObjectId && string.Equals(sequence.OwnerColumn, column.Name, StringComparison.OrdinalIgnoreCase));
                        yield return
                        [
                            database, table.Schema, table.Name, column.Name, (long)ordinal + 1,
                            SystemColumnDefault(column), column.IsNullable ? "YES" : "NO", SystemColumnDataType(column),
                            SystemCharacterMaximumLength(column.Type),
                            null, // No character-set byte bound is stored in the catalog.
                            SystemNumericPrecision(column.Type), SystemNumericRadix(column.Type.Type), SystemNumericScale(column.Type),
                            SystemDateTimePrecision(column.Type.Type),
                            column.Identity is null ? "NO" : "YES",
                            column.Identity is { } identity ? identity.IsAlways ? "ALWAYS" : "BY DEFAULT" : null,
                            sequence?.Options.Start.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            sequence?.Options.Increment.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            sequence?.Options.Maximum.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            sequence?.Options.Minimum.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            sequence is null ? null : sequence.Options.Cycle ? "YES" : "NO",
                            column.Generation is null ? "NEVER" : "ALWAYS", column.GenerationExpression, ColumnIdentifier(ordinal),
                        ];
                    }
                    break;

                case "TABLE_CONSTRAINTS":
                    foreach (var key in SystemKeyConstraints(catalog, table))
                    {
                        yield return
                        [
                            database, table.Schema, key.Name, database, table.Schema, table.Name,
                            key.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE", "NO", "NO",
                        ];
                    }
                    foreach (var constraint in table.Constraints)
                    {
                        yield return
                        [
                            database, table.Schema, constraint.Name, database, table.Schema, table.Name,
                            constraint.Kind == SqlCatalogConstraintKind.Reference ? "FOREIGN KEY" : "CHECK",
                            constraint.IsDeferrable ? "YES" : "NO", constraint.InitiallyDeferred ? "YES" : "NO",
                        ];
                    }
                    break;

                case "KEY_COLUMN_USAGE":
                    foreach (var key in SystemKeyConstraints(catalog, table))
                    {
                        for (int ordinal = 0; ordinal < key.Columns.Count; ordinal++)
                        {
                            yield return [database, table.Schema, key.Name, database, table.Schema, table.Name, key.Columns[ordinal], (long)ordinal + 1];
                        }
                    }
                    foreach (var constraint in table.Constraints)
                    {
                        if (constraint.Kind != SqlCatalogConstraintKind.Reference) { continue; }
                        for (int ordinal = 0; ordinal < constraint.Columns.Count; ordinal++)
                        {
                            yield return [database, table.Schema, constraint.Name, database, table.Schema, table.Name, constraint.Columns[ordinal], (long)ordinal + 1];
                        }
                    }
                    break;

                case "REFERENTIAL_CONSTRAINTS":
                    foreach (var constraint in table.Constraints)
                    {
                        if (constraint.Kind != SqlCatalogConstraintKind.Reference) { continue; }
                        // Foreign keys store a target column set, not an index
                        // identity. Prefer its primary key, then a stable unique
                        // index name when multiple indexes enforce that same set.
                        string? referencedConstraint = null;
                        SqlCatalogTable? referencedTable = null;
                        if (catalog.TryGetTable(constraint.ReferencedSchema!, constraint.ReferencedTable!, out var target))
                        {
                            referencedTable = target;
                            bool primary = false;
                            foreach (var key in SystemKeyConstraints(catalog, target))
                            {
                                if (!SameConstraintColumns(key.Columns, constraint.ReferencedColumns)) { continue; }
                                if (referencedConstraint is null || key.IsPrimaryKey && !primary || key.IsPrimaryKey == primary &&
                                    StringComparer.OrdinalIgnoreCase.Compare(key.Name, referencedConstraint) < 0)
                                { (referencedConstraint, primary) = (key.Name, key.IsPrimaryKey); }
                            }
                        }
                        yield return
                        [
                            database, table.Schema, constraint.Name,
                            referencedConstraint is null ? null : database,
                            referencedConstraint is null ? null : referencedTable!.Schema,
                            referencedConstraint, "NONE", ReferentialActionText(constraint.OnUpdate),
                            ReferentialActionText(constraint.OnDelete),
                        ];
                    }
                    break;

                case "CHECK_CONSTRAINTS":
                    foreach (var constraint in table.Constraints)
                    {
                        if (constraint.Kind != SqlCatalogConstraintKind.Check) { continue; }
                        yield return [database, table.Schema, constraint.Name, constraint.CheckExpression];
                    }
                    break;

                case "INDEXES":
                    foreach (var index in catalog.GetIndexes(table.ObjectId))
                    {
                        for (int ordinal = 0; ordinal < index.ColumnNames.Count; ordinal++)
                        {
                            yield return
                            [
                                database, table.Schema, table.Name, index.Name, index.ColumnNames[ordinal], (long)ordinal + 1,
                                index.IsUnique ? "YES" : "NO", index.IsPrimaryKey ? "YES" : "NO", index.Predicate,
                                index.Spatial is { } spatial ? spatial.Direction :
                                index.Analyzer is { } analyzer ? "FULLTEXT (" + analyzer.Name + ")" :
                                ((int)index.KeyOrders[ordinal] & 2) != 0 ? "DESC" : null,
                                index.KeyOrders[ordinal] == SqlCatalogIndexKeyOrder.AscendingNullsLast ? "LAST" :
                                    index.KeyOrders[ordinal] == SqlCatalogIndexKeyOrder.DescendingNullsFirst ? "FIRST" : null,
                                index.IsClustered ? "YES" : "NO",
                            ];
                        }
                        for (int ordinal = 0; ordinal < index.IncludedColumns.Count; ordinal++)
                        {
                            yield return
                            [
                                database, table.Schema, table.Name, index.Name, index.IncludedColumns[ordinal],
                                (long)index.ColumnNames.Count + ordinal + 1, index.IsUnique ? "YES" : "NO", "NO",
                                index.Predicate, "INCLUDE", null, "NO",
                            ];
                        }
                    }
                    break;

                default:
                    throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SystemViewNotExecutable, view.Schema, view.Name));
            }
        }
    }

    private static IEnumerable<object?[]> EnumerateOwnershipRows(
        SqlCatalogSnapshot catalog, string database, CancellationToken cancellationToken)
    {
        foreach (var view in catalog.Views)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return [database, view.Schema, view.Name, "VIEW", view.Name, SystemOwner(view.Owner), view.OwningSchema];
        }
        foreach (var table in catalog.Tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return [database, table.Schema, table.Name, "TABLE", table.Name, SystemOwner(table.Owner), table.OwningSchema];
            foreach (var index in catalog.GetIndexes(table.ObjectId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return [database, table.Schema, table.Name, "INDEX", index.Name, SystemOwner(index.Owner), index.OwningSchema];
            }
        }
        foreach (var schema in catalog.Namespaces)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return [database, schema.Name, null, "SCHEMA", schema.Name, SystemOwner(schema.Owner), schema.OwningSchema];
        }
        foreach (var function in catalog.Functions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = $"{function.Name}({SystemFunctionParameterTypes(function)})";
            yield return [database, null, null, "FUNCTION", name, SystemOwner(function.Owner), function.OwningSchema];
        }
        foreach (var domain in catalog.Domains)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return [database, null, null, domain.Enum is null ? "DOMAIN" : "TYPE", domain.Name, SystemOwner(domain.Owner), domain.OwningSchema];
        }

        Dictionary<ulong, SqlCatalogTable>? tablesById = null;
        foreach (var sequence in catalog.Sequences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tablesById is null && sequence.OwnerTableId != 0)
            {
                tablesById = new(catalog.Tables.Count);
                foreach (var table in catalog.Tables) { tablesById.Add(table.ObjectId, table); }
            }
            var owner = sequence.OwnerTableId == 0 ? null : tablesById!.GetValueOrDefault(sequence.OwnerTableId);
            yield return [database, sequence.Schema, owner?.Name, "SEQUENCE", sequence.Name,
                SystemOwner(owner?.Owner ?? DatabaseObjectOwner.Adhoc), owner?.OwningSchema];
        }
    }

    private static IEnumerable<object?[]> EnumerateEnumLabels(SqlCatalogSnapshot snapshot)
    {
        foreach (var type in snapshot.Domains)
        {
            if (type.Enum is not { } definition) { continue; }
            long position = 0;
            foreach (var label in definition.Labels)
            {
                yield return [type.Name, label.Text, ++position, SystemOwner(type.Owner), type.OwningSchema];
            }
        }
    }

    private IEnumerable<object?[]> EnumerateTypeRows(bool domainsOnly, SqlCatalogSnapshot snapshot)
    {
        foreach (var type in _definitions.Functions.Types)
        {
            if (type.IsSqlDefined) { continue; }
            if (domainsOnly)
            {
                if (type.IsDomain) { yield return [type.Name, type.BaseType!.Name, "NO", null, null]; }
            }
            else
            {
                yield return [type.Name, type.BaseType?.Name ?? type.Name, type.IsDomain ? "YES" : "NO", "NO", null, null,
                    type.IsDomain ? null : TypeAliases(type)];
            }
        }
        foreach (var domain in snapshot.Domains)
        {
            string owner = SystemOwner(domain.Owner);
            if (domain.Enum is not null)
            {
                if (!domainsOnly) { yield return [domain.Name, "ENUM", "NO", "YES", owner, domain.OwningSchema, null]; }
                continue;
            }
            yield return domainsOnly
                ? [domain.Name, domain.BaseType, "YES", owner, domain.OwningSchema]
                : [domain.Name, domain.BaseType, "YES", "YES", owner, domain.OwningSchema, null];
        }
    }

    private static string? TypeAliases(SqlType type)
    {
        var aliases = new StringBuilder();
        foreach (string name in SqlTypeModifiers.TypeNames(type.Storage.Type))
        {
            if (name == type.Name) { continue; }
            if (aliases.Length != 0) { aliases.Append(", "); }
            aliases.Append(name);
        }
        return aliases.Length == 0 ? null : aliases.ToString();
    }

    /// <summary>Frozen native overloads, persisted SQL overloads from the catalog snapshot, and special forms.</summary>
    private static IEnumerable<object?[]> EnumerateFunctionRows(SqlFunctionCatalog catalog, SqlCatalogSnapshot snapshot)
    {
        foreach (var function in catalog)
        {
            if (function is SqlExpressionFunction) { continue; }
            var types = new StringBuilder();
            var parameters = function.Parameters;
            for (int index = 0; index < parameters.Count; index++)
            {
                types.Append(index == 0 ? string.Empty : ", ").Append(parameters[index].Name);
            }
            if (function.VariadicParameter is { } variadic)
            {
                types.Append(parameters.Count == 0 ? string.Empty : ", ").Append(variadic.Name).Append(" ...");
            }
            else if (parameters.Count == 0 && function.Kind == SqlFunctionKind.Aggregate)
            {
                types.Append('*'); // a parameterless aggregate is called as name(*), as COUNT(*) is
            }

            yield return
            [
                function.Name,
                function.Kind == SqlFunctionKind.Scalar ? "SCALAR" : "AGGREGATE",
                types.ToString(),
                (long)parameters.Count,
                function.ReturnType.Name,
                // An aggregate is never folded and never admitted in a CHECK, so volatility does not
                // apply to it: NULL, rather than a VOLATILE that would call SUM non-deterministic.
                function.Kind == SqlFunctionKind.Aggregate ? null : function.Volatility switch
                {
                    SqlFunctionVolatility.Immutable => "IMMUTABLE",
                    SqlFunctionVolatility.Stable => "STABLE",
                    _ => "VOLATILE",
                },
                function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput ? "RETURNS NULL ON NULL INPUT" : "CALLED ON NULL INPUT",
                SqlStandardLibrary.Contains(function) ? "YES" : "NO",
                "NO",
                null,
                null,
            ];
        }

        foreach (var function in snapshot.Functions)
        {
            yield return [function.Name, SqlFunctionResultSet.IsSet(function.ReturnType) ? "TABLE" : "SCALAR", SystemFunctionParameterTypes(function),
                (long)function.ParameterTypes.Count, function.ReturnType, function.Volatility,
                function.IsStrict ? "RETURNS NULL ON NULL INPUT" : "CALLED ON NULL INPUT", "NO", "YES",
                SystemOwner(function.Owner), function.OwningSchema];
        }

        foreach (string form in SqlStandardLibrary.SpecialForms)
        {
            yield return [form, "SPECIAL FORM", null, null, null, null, null, "YES", "NO", null, null];
        }
    }

    private static string SystemFunctionParameterTypes(SqlCatalogFunction function)
        => string.Join(", ", function.ParameterTypes);

    internal static IEnumerable<(string Name, IReadOnlyList<string> Columns, bool IsPrimaryKey)> SystemKeyConstraints(
        SqlCatalogSnapshot catalog, SqlCatalogTable table)
    {
        var indexes = catalog.GetIndexes(table.ObjectId);
        foreach (var index in indexes)
        {
            if (!index.IsUnique || index.Predicate is not null) { continue; }
            yield return (index.Name, index.ColumnNames, index.IsPrimaryKey);
        }
    }

    private static string SystemOwner(DatabaseObjectOwner owner)
        => owner == DatabaseObjectOwner.Schema ? "Schema" : "Adhoc";

    // The catalog stores a DEFAULT as the canonical SQL text of its literal, which is the
    // default clause ISO's COLUMN_DEFAULT reports.
    private static string? SystemColumnDefault(SqlCatalogColumn column)
    {
        if (column.DefaultLiteral is null) { return null; }
        var expression = SqlPersistedExpression.Load(column.DefaultLiteral, $"DEFAULT of column '{column.Name}'");
        if (expression is not SqlLiteralExpression { LiteralType: SqlLiteralType.String } literal) { return column.DefaultLiteral; }
        if (column.Type.Type is not (DatabaseType.Date or DatabaseType.Time or DatabaseType.DateTime or DatabaseType.DateTimeOffset or DatabaseType.TimeSpan or DatabaseType.Binary)) { return column.DefaultLiteral; }
        object? value = ResolveDefault(column, literal.Value);
        return value switch
        {
            DateOnly date => "DATE '" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "'",
            TimeOnly time => "TIME '" + time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.') + "'",
            DateTime timestamp => "TIMESTAMP '" + timestamp.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.') + "'",
            DateTimeOffset instant => "TIMESTAMPTZ '" + instant.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture) + "'",
            TimeSpan interval => "INTERVAL '" + (interval.Ticks < 0 ? "-PT" : "PT") + (Math.Abs((decimal)interval.Ticks) / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture) + "S'",
            byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
            _ => column.DefaultLiteral,
        };
    }

    private static string ColumnIdentifier(int ordinal) => (ordinal + 1).ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<object?[]> ElementRows(string database, string schema, string name, string kind,
        IReadOnlyList<SqlCatalogColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i].Type.ElementType is not { } element) { continue; }
            string identifier = ColumnIdentifier(i);
            yield return
            [
                database, schema, name, kind, identifier, SystemDataType(element.Type),
                SystemCharacterMaximumLength(element), null,
                SystemNumericPrecision(element), SystemNumericRadix(element.Type), SystemNumericScale(element),
                SystemDateTimePrecision(element.Type), "a" + identifier,
            ];
        }
    }

    // The catalog retains shared type identities rather than lexical SQL
    // aliases. Report a canonical SQL name; size and precision have ISO columns.
    private string SystemColumnDataType(SqlCatalogColumn column)
    {
        if (SqlSpatialModifier.IsSpatial(column.Type.Type) && column.Spatial is { } modifier)
        {
            return modifier.Format(column.Type.Type);
        }
        return column.DomainName is { } typeName && _definitions.Functions.Types.Find(typeName)?.Enum is not null
            ? "USER-DEFINED" : SystemDataType(column.Type.Type);
    }

    private static string SystemDataType(DatabaseType type) => type switch
    {
        DatabaseType.Boolean => "BOOLEAN",
        DatabaseType.Int8 => "TINYINT",
        DatabaseType.Int16 => "SMALLINT",
        DatabaseType.Int32 => "INTEGER",
        DatabaseType.Int64 => "BIGINT",
        DatabaseType.Float32 => "REAL",
        DatabaseType.Float64 => "DOUBLE PRECISION",
        DatabaseType.Decimal => "NUMERIC",
        DatabaseType.Character => "CHARACTER",
        DatabaseType.String => "CHARACTER VARYING",
        DatabaseType.Binary => "BINARY VARYING",
        DatabaseType.Date => "DATE",
        DatabaseType.Time => "TIME",
        DatabaseType.DateTime => "TIMESTAMP",
        DatabaseType.DateTimeOffset => "TIMESTAMP WITH TIME ZONE",
        DatabaseType.TimeSpan => "INTERVAL",
        DatabaseType.Guid => "UUID",
        DatabaseType.Json => "JSON",
        DatabaseType.JsonBinary => "JSONB",
        DatabaseType.Geometry => "GEOMETRY",
        DatabaseType.Geography => "GEOGRAPHY",
        DatabaseType.Array => "ARRAY",
        _ => "UNKNOWN",
    };

    private static long? SystemCharacterMaximumLength(DatabaseTypeInfo type)
        => type.Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Binary ? type.MaxLength : null;

    private static long? SystemNumericPrecision(DatabaseTypeInfo type) => type.Type switch
    {
        DatabaseType.Int8 => 8,
        DatabaseType.Int16 => 16,
        DatabaseType.Int32 => 32,
        DatabaseType.Int64 => 64,
        DatabaseType.Float32 => 24,
        DatabaseType.Float64 => 53,
        DatabaseType.Decimal => type.Precision,
        _ => null,
    };

    private static long? SystemNumericRadix(DatabaseType type) => type switch
    {
        DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 or
            DatabaseType.Float32 or DatabaseType.Float64 => 2,
        DatabaseType.Decimal => 10,
        _ => null,
    };

    private static long? SystemNumericScale(DatabaseTypeInfo type) => type.Type switch
    {
        DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 => 0,
        DatabaseType.Decimal => type.Scale,
        _ => null,
    };

    private static long? SystemDateTimePrecision(DatabaseType type) => type switch
    {
        DatabaseType.Date => 0,
        DatabaseType.Time or DatabaseType.DateTime or DatabaseType.DateTimeOffset => 7,
        _ => null,
    };
    private static string ReferentialActionText(SqlCatalogReferentialAction action) => action switch
    {
        SqlCatalogReferentialAction.Cascade => "CASCADE",
        SqlCatalogReferentialAction.Restrict => "RESTRICT",
        SqlCatalogReferentialAction.NoAction => "NO ACTION",
        SqlCatalogReferentialAction.SetNull => "SET NULL",
        SqlCatalogReferentialAction.SetDefault => "SET DEFAULT",
        _ => throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.DeleteActionUnknown),
    };

}
