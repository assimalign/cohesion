using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class SqlCatalogReader
{
    internal const string InformationSchema = "INFORMATION_SCHEMA";
    internal const string CohesionSchema = "COHESION_SCHEMA";

    // The INFORMATION_SCHEMA catalog omits virtual relations. The database tests check
    // this inventory against the engine's registry and bind each view over TCP.
    internal static ImmutableDictionary<string, ImmutableArray<string>> SystemViews { get; } =
        ImmutableDictionary.Create<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase)
            .Add(InformationSchema, ["CHECK_CONSTRAINTS", "COLUMNS", "ELEMENT_TYPES", "KEY_COLUMN_USAGE", "REFERENTIAL_CONSTRAINTS",
                "SCHEMATA", "SEQUENCES", "TABLES", "TABLE_CONSTRAINTS", "VIEWS"])
            .Add(CohesionSchema, ["DOMAINS", "ENUM_LABELS", "FUNCTIONS", "INDEXES", "OBJECT_OWNERSHIP", "TYPES", "USERS"]);

    internal static bool IsSystemSchema(string? schema) => string.Equals(schema, InformationSchema, StringComparison.OrdinalIgnoreCase)
        || string.Equals(schema, CohesionSchema, StringComparison.OrdinalIgnoreCase);

    public static async ValueTask<SqlCatalog> ReadAsync(SqlConnection connection,
        CancellationToken cancellationToken = default)
    {
        var schemas = await connection.QueryAsync(
            "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA ORDER BY SCHEMA_NAME;", cancellationToken: cancellationToken).ConfigureAwait(false);
        var tables = await connection.QueryAsync("""
            SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        var views = await connection.QueryAsync("""
            SELECT TABLE_SCHEMA, TABLE_NAME, VIEW_DEFINITION, CHECK_OPTION, IS_UPDATABLE
            FROM INFORMATION_SCHEMA.VIEWS ORDER BY TABLE_NAME;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        var sequences = await connection.QueryAsync("""
            SELECT SEQUENCE_SCHEMA, SEQUENCE_NAME, DATA_TYPE, NUMERIC_PRECISION, START_VALUE,
                   INCREMENT, MINIMUM_VALUE, MAXIMUM_VALUE, CYCLE_OPTION
            FROM INFORMATION_SCHEMA.SEQUENCES ORDER BY SEQUENCE_NAME;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        var functions = await connection.QueryAsync("""
            SELECT FUNCTION_NAME, FUNCTION_KIND, PARAMETER_TYPES, RETURN_TYPE, VOLATILITY, NULL_BEHAVIOR
            FROM COHESION_SCHEMA.FUNCTIONS WHERE IS_BUILT_IN = 'NO' AND IS_SQL_DEFINED = 'YES'
            ORDER BY FUNCTION_NAME, PARAMETER_TYPES;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        var types = await connection.QueryAsync("""
            SELECT TYPE_NAME, BASE_TYPE, ALIASES, OWNER, OWNING_SCHEMA FROM COHESION_SCHEMA.TYPES
            WHERE IS_SQL_DEFINED = 'YES' AND IS_DOMAIN = 'NO' ORDER BY TYPE_NAME;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        ILookup<string, string>? enumLabels = null;
        if (types.Any(row => row["BASE_TYPE"] is "ENUM"))
        {
            var labels = await connection.QueryAsync("""
                SELECT TYPE_NAME, LABEL FROM COHESION_SCHEMA.ENUM_LABELS ORDER BY TYPE_NAME, POSITION;
                """, cancellationToken: cancellationToken).ConfigureAwait(false);
            enumLabels = labels.ToLookup(row => row.GetString("TYPE_NAME"), row => row.GetString("LABEL"),
                StringComparer.OrdinalIgnoreCase);
        }
        var domains = await connection.QueryAsync("""
            SELECT DOMAIN_NAME, BASE_TYPE, OWNER, OWNING_SCHEMA FROM COHESION_SCHEMA.DOMAINS
            WHERE IS_SQL_DEFINED = 'YES' ORDER BY DOMAIN_NAME;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        var owners = await connection.QueryAsync("""
            SELECT TABLE_SCHEMA, TABLE_NAME, OBJECT_TYPE, OBJECT_NAME, OWNER, OWNING_SCHEMA
            FROM COHESION_SCHEMA.OBJECT_OWNERSHIP
            WHERE OBJECT_TYPE IN ('TABLE', 'VIEW', 'INDEX');
            """, cancellationToken: cancellationToken).ConfigureAwait(false);

        var ownership = new Dictionary<(SqlObjectName, string, string), SqlOwnership>();
        foreach (SqlRow row in owners)
        {
            ownership[(RelationName(row), row.GetString("OBJECT_TYPE"), row.GetString("OBJECT_NAME"))] = ReadOwnership(row);
        }

        var tablesBySchema = tables.Select(row =>
        {
            var name = RelationName(row);
            return new SqlTableMetadata(name, ownership.GetValueOrDefault((name, "TABLE", name.Name)));
        }).ToLookup(table => table.Name.Schema);
        var viewsBySchema = views.Select(row =>
        {
            var name = RelationName(row);
            return new SqlViewMetadata(name, row.GetString("VIEW_DEFINITION"), row.GetString("CHECK_OPTION"),
                IsYes(row, "IS_UPDATABLE"), ownership.GetValueOrDefault((name, "VIEW", name.Name)));
        }).ToLookup(view => view.Name.Schema);
        var sequencesBySchema = sequences.ToLookup(row => row.GetString("SEQUENCE_SCHEMA"), row =>
            new SqlSequenceMetadata(row.GetString("SEQUENCE_NAME"), row.GetString("DATA_TYPE"),
                row.GetInt64("NUMERIC_PRECISION"), row.GetString("START_VALUE"), row.GetString("INCREMENT"),
                row.GetString("MINIMUM_VALUE"), row.GetString("MAXIMUM_VALUE"), IsYes(row, "CYCLE_OPTION")));

        return new SqlCatalog(
            [.. schemas.Select(row => row.GetString("SCHEMA_NAME"))
                .Where(schema => !IsSystemSchema(schema))
                .Select(schema => new SqlSchemaMetadata(schema, [.. tablesBySchema[schema]], [.. viewsBySchema[schema]],
                    [.. sequencesBySchema[schema]]))],
            [.. functions.Select(ReadFunction)],
            [.. types.Select(row => ReadType(row, ReadOwnership(row), enumLabels))],
            [.. domains.Select(row => new SqlDomainMetadata(row.GetString("DOMAIN_NAME"), row.GetString("BASE_TYPE"), ReadOwnership(row)))],
            ownership);
    }

    internal static async ValueTask<SqlBuiltIns> ReadBuiltInsAsync(SqlConnection connection,
        CancellationToken cancellationToken = default)
    {
        var functions = await connection.QueryAsync("""
            SELECT FUNCTION_NAME, FUNCTION_KIND, PARAMETER_TYPES, RETURN_TYPE, VOLATILITY, NULL_BEHAVIOR
            FROM COHESION_SCHEMA.FUNCTIONS WHERE IS_BUILT_IN = 'YES' ORDER BY FUNCTION_NAME, PARAMETER_TYPES;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        var types = await connection.QueryAsync("""
            SELECT TYPE_NAME, BASE_TYPE, ALIASES FROM COHESION_SCHEMA.TYPES
            WHERE IS_SQL_DEFINED = 'NO' AND IS_DOMAIN = 'NO' ORDER BY TYPE_NAME;
            """, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new([.. functions.Select(ReadFunction)], [.. types.Select(row => ReadType(row))]);
    }

    internal static async ValueTask<IReadOnlyList<SqlColumnMetadata>> ReadSystemColumnsAsync(SqlConnection connection,
        SqlObjectName name, CancellationToken cancellationToken = default)
    {
        // The result header has names, ordinals and types. It carries no nullability.
        var result = await connection.QueryAsync($"SELECT * FROM {name.QuotedName} LIMIT 0;",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. result.Columns.Select(column => new SqlColumnMetadata(column.Name, column.Ordinal + 1L,
            column.Type switch
            {
                DatabaseType.String => "CHARACTER VARYING",
                DatabaseType.Int64 => "BIGINT",
                _ => column.Type.ToString(),
            }, column.MaxLength, null, null, null, null, null, null))];
    }

    public static async ValueTask<IReadOnlyList<SqlColumnMetadata>> ReadColumnsAsync(SqlConnection connection, SqlObjectName name,
        CancellationToken cancellationToken = default)
    {
        var rows = await connection.QueryAsync("""
            SELECT c.COLUMN_NAME, c.ORDINAL_POSITION, c.DATA_TYPE, c.CHARACTER_MAXIMUM_LENGTH, c.NUMERIC_PRECISION,
                   c.NUMERIC_SCALE, c.DATETIME_PRECISION, c.IS_NULLABLE, c.COLUMN_DEFAULT, c.IS_IDENTITY,
                   c.IDENTITY_GENERATION, c.IDENTITY_START, c.IDENTITY_INCREMENT, c.IDENTITY_MINIMUM, c.IDENTITY_MAXIMUM,
                   c.IDENTITY_CYCLE, e.DATA_TYPE AS ELEMENT_TYPE, e.CHARACTER_MAXIMUM_LENGTH AS ELEMENT_LENGTH,
                   e.NUMERIC_PRECISION AS ELEMENT_PRECISION, e.NUMERIC_SCALE AS ELEMENT_SCALE
            FROM INFORMATION_SCHEMA.COLUMNS AS c
            LEFT JOIN INFORMATION_SCHEMA.ELEMENT_TYPES AS e
              ON e.OBJECT_CATALOG = c.TABLE_CATALOG AND e.OBJECT_SCHEMA = c.TABLE_SCHEMA AND e.OBJECT_NAME = c.TABLE_NAME
             AND e.OBJECT_TYPE IN ('TABLE', 'VIEW') AND e.COLLECTION_TYPE_IDENTIFIER = c.DTD_IDENTIFIER
            WHERE c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @table ORDER BY c.ORDINAL_POSITION;
            """, Parameters(name), cancellationToken).ConfigureAwait(false);

        return [.. rows.Select(row => new SqlColumnMetadata(row.GetString("COLUMN_NAME"), row.GetInt64("ORDINAL_POSITION"),
            row.GetString("DATA_TYPE"), (long?)row["CHARACTER_MAXIMUM_LENGTH"], (long?)row["NUMERIC_PRECISION"],
            (long?)row["NUMERIC_SCALE"], (long?)row["DATETIME_PRECISION"],
            IsYes(row, "IS_NULLABLE"), row["COLUMN_DEFAULT"] as string, IsYes(row, "IS_IDENTITY")
                ? new SqlIdentityMetadata(row["IDENTITY_GENERATION"] as string, row["IDENTITY_START"] as string,
                    row["IDENTITY_INCREMENT"] as string, row["IDENTITY_MINIMUM"] as string,
                    row["IDENTITY_MAXIMUM"] as string, (row["IDENTITY_CYCLE"] as string) switch
                    {
                        "YES" => true,
                        "NO" => false,
                        _ => null,
                    })
                : null, ElementType(row)))];
    }

    private static string? ElementType(SqlRow row) => row["ELEMENT_TYPE"] switch
    {
        "CHARACTER VARYING" => row["ELEMENT_LENGTH"] is long length ? FormattableString.Invariant($"VARCHAR({length})") : "TEXT",
        "CHARACTER" when row["ELEMENT_LENGTH"] is long length => FormattableString.Invariant($"CHAR({length})"),
        "BINARY VARYING" => "BYTEA",
        "NUMERIC" when row["ELEMENT_PRECISION"] is long precision && row["ELEMENT_SCALE"] is long scale
            => FormattableString.Invariant($"NUMERIC({precision},{scale})"),
        string type => type,
        _ => null,
    };

    public static async ValueTask<SqlTableDetails> ReadTableAsync(SqlConnection connection, SqlObjectName name,
        IReadOnlyDictionary<(SqlObjectName Table, string Kind, string Name), SqlOwnership> ownership,
        IReadOnlyList<SqlColumnMetadata> columns, CancellationToken cancellationToken = default)
    {
        var parameters = Parameters(name);
        var constraints = await connection.QueryAsync("""
            SELECT CONSTRAINT_NAME, CONSTRAINT_TYPE, IS_DEFERRABLE, INITIALLY_DEFERRED
            FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
            ORDER BY CONSTRAINT_NAME;
            """, parameters, cancellationToken).ConfigureAwait(false);
        var keyColumns = await connection.QueryAsync("""
            SELECT CONSTRAINT_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION;
            """, parameters, cancellationToken).ConfigureAwait(false);
        var references = await connection.QueryAsync("""
            SELECT DISTINCT r.CONSTRAINT_NAME, r.MATCH_OPTION, r.UPDATE_RULE, r.DELETE_RULE,
                   target.TABLE_SCHEMA AS REFERENCED_SCHEMA, target.TABLE_NAME AS REFERENCED_TABLE,
                   k.COLUMN_NAME, k.ORDINAL_POSITION
            FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS AS source
            JOIN INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS AS r
              ON r.CONSTRAINT_CATALOG = source.CONSTRAINT_CATALOG AND r.CONSTRAINT_SCHEMA = source.CONSTRAINT_SCHEMA
             AND r.CONSTRAINT_NAME = source.CONSTRAINT_NAME
            LEFT JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS AS target
              ON target.CONSTRAINT_CATALOG = r.UNIQUE_CONSTRAINT_CATALOG AND target.CONSTRAINT_SCHEMA = r.UNIQUE_CONSTRAINT_SCHEMA
             AND target.CONSTRAINT_NAME = r.UNIQUE_CONSTRAINT_NAME AND target.CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE')
            LEFT JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE AS k
              ON k.CONSTRAINT_CATALOG = target.CONSTRAINT_CATALOG AND k.CONSTRAINT_SCHEMA = target.CONSTRAINT_SCHEMA
             AND k.CONSTRAINT_NAME = target.CONSTRAINT_NAME AND k.TABLE_CATALOG = target.TABLE_CATALOG
             AND k.TABLE_SCHEMA = target.TABLE_SCHEMA AND k.TABLE_NAME = target.TABLE_NAME
            WHERE source.TABLE_SCHEMA = @schema AND source.TABLE_NAME = @table AND source.CONSTRAINT_TYPE = 'FOREIGN KEY'
            ORDER BY k.ORDINAL_POSITION;
            """, parameters, cancellationToken).ConfigureAwait(false);
        var checks = await connection.QueryAsync("""
            SELECT c.CONSTRAINT_NAME, c.CHECK_CLAUSE FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS AS c
            JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS AS t
              ON c.CONSTRAINT_CATALOG = t.CONSTRAINT_CATALOG AND c.CONSTRAINT_SCHEMA = t.CONSTRAINT_SCHEMA
             AND c.CONSTRAINT_NAME = t.CONSTRAINT_NAME
            WHERE t.TABLE_SCHEMA = @schema AND t.TABLE_NAME = @table AND t.CONSTRAINT_TYPE = 'CHECK';
            """, parameters, cancellationToken).ConfigureAwait(false);
        var indexes = await connection.QueryAsync("""
            SELECT INDEX_NAME, COLUMN_NAME, IS_UNIQUE, IS_PRIMARY_KEY, PREDICATE, DIRECTION, NULL_PLACEMENT
            FROM COHESION_SCHEMA.INDEXES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
            ORDER BY INDEX_NAME, ORDINAL_POSITION;
            """, parameters, cancellationToken).ConfigureAwait(false);

        var columnsByKey = keyColumns.ToLookup(row => row.GetString("CONSTRAINT_NAME"), row => row.GetString("COLUMN_NAME"));
        var referencesByKey = references.ToLookup(row => row.GetString("CONSTRAINT_NAME"));
        var clausesByName = checks.ToLookup(row => row.GetString("CONSTRAINT_NAME"));
        var keys = new List<SqlKeyMetadata>();
        var checkConstraints = new List<SqlCheckMetadata>();
        foreach (SqlRow constraint in constraints)
        {
            string constraintName = constraint.GetString("CONSTRAINT_NAME");
            string kind = constraint.GetString("CONSTRAINT_TYPE");
            bool deferrable = IsYes(constraint, "IS_DEFERRABLE");
            bool deferred = IsYes(constraint, "INITIALLY_DEFERRED");
            if (kind == "CHECK")
            {
                checkConstraints.Add(new SqlCheckMetadata(constraintName,
                    SingleValue(clausesByName[constraintName], "CHECK_CLAUSE"), deferrable, deferred));
            }
            else if (kind is "PRIMARY KEY" or "UNIQUE" or "FOREIGN KEY")
            {
                keys.Add(new SqlKeyMetadata(constraintName, kind, [.. columnsByKey[constraintName]], deferrable, deferred,
                    kind == "FOREIGN KEY" ? ReadReference(referencesByKey[constraintName]) : null));
            }
        }

        return new SqlTableDetails(columns, keys, [.. indexes.GroupBy(row => row.GetString("INDEX_NAME"))
            .Select(group => ReadIndex(group, ownership.GetValueOrDefault((name, "INDEX", group.Key))))], checkConstraints);
    }

    internal static SqlIndexMetadata ReadIndex(IGrouping<string, SqlRow> rows, SqlOwnership? ownership)
    {
        const string fullText = "FULLTEXT (";
        var keys = new List<SqlIndexColumn>();
        var included = new List<string>();
        string? analyzer = null;
        foreach (var row in rows)
        {
            string column = row.GetString("COLUMN_NAME");
            string? direction = row["DIRECTION"] as string;
            if (direction == "INCLUDE")
            {
                included.Add(column);
                continue;
            }

            // DIALECT.md documents the analyzer in DIRECTION on every full-text key.
            if (direction is not null && direction.StartsWith(fullText, StringComparison.Ordinal)
                && direction.EndsWith(')') && direction.Length > fullText.Length + 1)
            {
                analyzer ??= direction[fullText.Length..^1];
                direction = null;
            }
            keys.Add(new SqlIndexColumn(column, direction, row["NULL_PLACEMENT"] as string));
        }

        var first = rows.First();
        return new SqlIndexMetadata(rows.Key, keys, included, IsYes(first, "IS_UNIQUE"), IsYes(first, "IS_PRIMARY_KEY"),
            first["PREDICATE"] as string, analyzer, ownership);
    }

    private static SqlForeignReference ReadReference(IEnumerable<SqlRow> rows)
    {
        var candidates = rows.ToArray();
        // Constraint names can repeat across tables. The catalog supplies only the schema and
        // constraint names here, so show a target only when the join resolves it unambiguously.
        var targets = candidates.Select(row => (row["REFERENCED_SCHEMA"] as string, row["REFERENCED_TABLE"] as string))
            .Distinct().ToArray();
        SqlObjectName? table = targets is [(string schema, string name)] ? new SqlObjectName(schema, name) : null;
        var columns = candidates.GroupBy(row => row["ORDINAL_POSITION"]).Select(group => SingleValue(group, "COLUMN_NAME")).ToArray();
        return new SqlForeignReference(table,
            table.HasValue && columns.All(column => column is not null) ? [.. columns.OfType<string>()] : [],
            SingleValue(candidates, "MATCH_OPTION"), SingleValue(candidates, "UPDATE_RULE"), SingleValue(candidates, "DELETE_RULE"));
    }

    private static string? SingleValue(IEnumerable<SqlRow> rows, string column)
        => rows.Select(row => row[column] as string).Distinct().ToArray() is [var value] ? value : null;

    private static bool IsYes(SqlRow row, string column) => row.GetString(column) == "YES";

    private static SqlFunctionMetadata ReadFunction(SqlRow row) => new(row.GetString("FUNCTION_NAME"),
        row.GetString("FUNCTION_KIND"), row["PARAMETER_TYPES"] as string, row["RETURN_TYPE"] as string,
        row["VOLATILITY"] as string, row["NULL_BEHAVIOR"] as string);

    private static SqlTypeMetadata ReadType(SqlRow row, SqlOwnership? ownership = null, ILookup<string, string>? enumLabels = null)
    {
        string name = row.GetString("TYPE_NAME");
        string baseType = row.GetString("BASE_TYPE");
        return new(name, baseType, (row["ALIASES"] as string)?.Trim(),
            baseType == "ENUM" && enumLabels is not null ? [.. enumLabels[name]] : null, ownership);
    }

    private static SqlOwnership ReadOwnership(SqlRow row) => new(row.GetString("OWNER"), row["OWNING_SCHEMA"] as string);

    private static SqlObjectName RelationName(SqlRow row) => new(row.GetString("TABLE_SCHEMA"), row.GetString("TABLE_NAME"));

    private static Dictionary<string, object?> Parameters(SqlObjectName name) => new()
    {
        ["schema"] = name.Schema,
        ["table"] = name.Name,
    };
}
