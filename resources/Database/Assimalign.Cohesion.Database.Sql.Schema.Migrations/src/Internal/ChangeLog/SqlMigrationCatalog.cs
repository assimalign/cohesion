using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// A snapshot of definitions exposed by the SQL system views. A table includes its
/// columns, keys and indexes. A table and a view occupy the same name, as do a domain
/// and an enum. Keep the original spelling for diagnostics.
/// </summary>
internal sealed partial class SqlMigrationCatalog
{
    internal const string NoDefault = "no default";

    // Keep the actual definition even when the builders have no way to express
    // it. A declaration can still use the same name or supply a different default.
    internal readonly record struct Member(string[] Values)
    {
        internal bool SqlOnly { get; init; }
        internal bool GeneratedName { get; init; }
        internal bool NonLiteralDefault { get; init; }
        internal string? ByKeyName { get; init; }
        internal string? IndexAlias { get; init; }
    }

    internal sealed record Definition(string Label, string Description)
    {
        internal Dictionary<string, Member> Members { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal void Add(string name, string value) => Members.Add(name, new([value]));

        internal bool SqlOnlyColumn(string name)
            => Members.TryGetValue("column " + name, out var column) && column.SqlOnly;
    }

    internal Dictionary<string, Definition> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Quote punctuation in composite names so "a.b".c and a."b.c" cannot collide.
    private static string Identifier(string name)
        => name.All(c => char.IsLetterOrDigit(c) || c == '_') ? name : "\"" + name.Replace("\"", "\"\"") + "\"";

    private static string Qualified(string schema, string name) => Identifier(schema) + "." + Identifier(name);

    private static bool History(string schema, string table)
        => schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) &&
            (table.Equals(SqlChangeLogHistory.Table, StringComparison.OrdinalIgnoreCase) ||
             table.Equals(SqlSchemaHistory.Table, StringComparison.OrdinalIgnoreCase));

    // A fresh database has just dbo. The ownership view lists only database-local
    // definitions, so native functions and types cannot trigger a second rehearsal.
    internal static async ValueTask<(bool HasHistory, bool HasObjects)> InspectAsync(
        SqlDatabaseSession session, CancellationToken token = default)
    {
        bool history = false, objects = false;
        const string sql = "SELECT OBJECT_TYPE, TABLE_SCHEMA, OBJECT_NAME FROM COHESION_SCHEMA.OBJECT_OWNERSHIP";
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token).ConfigureAwait(false);
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
        {
            string name = Text(row, 2);
            switch (Text(row, 0))
            {
                case "SCHEMA" when name.Equals("dbo", StringComparison.OrdinalIgnoreCase):
                case "INDEX":
                case "SEQUENCE":
                    continue;
                case "TABLE" when History(Text(row, 1), name):
                    history |= name.Equals(SqlChangeLogHistory.Table, StringComparison.OrdinalIgnoreCase);
                    break;
                default:
                    objects = true;
                    break;
            }
        }
        return (history, objects);
    }

    /// <summary>
    /// With a declaration mark features it can omit. With a name map read only
    /// the declaration's temporary objects and translate their names back.
    /// </summary>
    internal static async ValueTask<SqlMigrationCatalog> ReadAsync(SqlDatabaseSession session,
        SqlCompiledSchema? declaration = null, SqlDeclarationNames? names = null, CancellationToken token = default)
    {
        var catalog = new SqlMigrationCatalog();
        var objects = catalog.Objects;
        bool full = declaration is null;
        string? Schema(string name) => names is null ? name : names.Schemas.GetValueOrDefault(name);
        var tables = new Dictionary<string, Definition>(StringComparer.OrdinalIgnoreCase);
        await ReadAsync("SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA", row =>
        {
            if (Schema(Text(row, 0)) is { } schema && !schema.Equals("dbo", StringComparison.OrdinalIgnoreCase))
            { objects.Add("schema " + schema, new("schema " + schema, "schema")); }
        }).ConfigureAwait(false);

        await ReadAsync("SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES", row =>
        {
            string owner = Text(row, 0), table = Text(row, 1);
            if (Schema(owner) is not { } schema || History(schema, table)) { return; }
            bool view = Text(row, 2) == "VIEW";
            if (view && !full) { return; }
            string key = Qualified(schema, table);
            var definition = new Definition((view ? "view " : "table ") + key, view ? "view" : "table");
            objects.Add("relation " + key, definition);
            tables.Add(Qualified(owner, table), definition);
        }).ConfigureAwait(false);

        await ReadAsync("SELECT TYPE_NAME, BASE_TYPE, IS_DOMAIN FROM COHESION_SCHEMA.TYPES WHERE IS_SQL_DEFINED = 'YES'", row =>
        {
            string name = Text(row, 0);
            bool domain = Text(row, 2) == "YES";
            if (!full)
            {
                if (!domain) { return; }
                if (names is not null)
                {
                    if (!names.Domains.TryGetValue(name, out string? original)) { return; }
                    name = original;
                }
                else if (!declaration!.Types.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) { return; }
            }
            objects.Add("type " + name, new((domain ? "domain " : "enum ") + name, Text(row, 1)));
        }).ConfigureAwait(false);

        if (full)
        {
            await ReadAsync("SELECT TYPE_NAME, LABEL, POSITION FROM COHESION_SCHEMA.ENUM_LABELS", row =>
            {
                objects["type " + Text(row, 0)].Add("label " + row.GetValue(2),
                    "'" + Text(row, 1).Replace("'", "''") + "'");
            }).ConfigureAwait(false);
            await ReadAsync("SELECT FUNCTION_NAME, PARAMETER_TYPES, FUNCTION_KIND, RETURN_TYPE, VOLATILITY, NULL_BEHAVIOR " +
                "FROM COHESION_SCHEMA.FUNCTIONS WHERE IS_SQL_DEFINED = 'YES'", row =>
            {
                string key = "function " + Text(row, 0);
                if (!objects.TryGetValue(key, out var function)) { objects.Add(key, function = new(key, "function")); }
                function.Add("overload (" + Text(row, 1) + ")",
                    $"{Text(row, 2)} RETURNS {Text(row, 3)} {Text(row, 4)} {Text(row, 5)}");
            }).ConfigureAwait(false);
            await ReadAsync("SELECT SEQUENCE_SCHEMA, SEQUENCE_NAME, DATA_TYPE, START_VALUE, MINIMUM_VALUE, MAXIMUM_VALUE, " +
                "INCREMENT, CYCLE_OPTION FROM INFORMATION_SCHEMA.SEQUENCES", row =>
            {
                string key = Qualified(Text(row, 0), Text(row, 1));
                objects.Add("relation " + key, new("sequence " + key, $"{Text(row, 2)} START {Text(row, 3)} MIN {Text(row, 4)} MAX {Text(row, 5)} " +
                    $"INCREMENT {Text(row, 6)} CYCLE {Text(row, 7)}"));
            }).ConfigureAwait(false);
            await ReadAsync("SELECT TABLE_SCHEMA, OBJECT_NAME, TABLE_NAME FROM COHESION_SCHEMA.OBJECT_OWNERSHIP " +
                "WHERE OBJECT_TYPE = 'SEQUENCE'", row =>
            {
                string key = Qualified(Text(row, 0), Text(row, 1));
                if (row.GetValue(2) is string owner)
                { objects["relation " + key].Add("owner table", Identifier(owner)); }
            }).ConfigureAwait(false);
            await ReadAsync("SELECT TABLE_SCHEMA, TABLE_NAME, VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS", row =>
            {
                if (Table(row) is { } view) { view.Add("definition", Text(row, 2)); }
            }).ConfigureAwait(false);
        }
        if (tables.Count == 0) { return catalog; }

        var elements = new Dictionary<(Definition, string), string>();
        await ReadAsync("SELECT OBJECT_SCHEMA, OBJECT_NAME, COLLECTION_TYPE_IDENTIFIER, DATA_TYPE, " +
            "CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE FROM INFORMATION_SCHEMA.ELEMENT_TYPES", row =>
        {
            if (Table(row) is { } table) { elements.Add((table, Text(row, 2)), DataType(row)); }
        }).ConfigureAwait(false);
        await ReadAsync("SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, " +
            "NUMERIC_PRECISION, NUMERIC_SCALE, IS_NULLABLE, COLUMN_DEFAULT, IS_GENERATED, GENERATION_EXPRESSION, " +
            "IDENTITY_GENERATION, IDENTITY_START, IDENTITY_INCREMENT, IDENTITY_MINIMUM, IDENTITY_MAXIMUM, " +
            "IDENTITY_CYCLE, DTD_IDENTIFIER FROM INFORMATION_SCHEMA.COLUMNS", row =>
        {
            if (Table(row) is not { } table) { return; }
            string type = DataType(row);
            bool generated = Text(row, 9) != "NEVER";
            bool sqlOnly = !full && (generated || type is "ARRAY" or "UNKNOWN" ||
                type.StartsWith("GEOGRAPHY", StringComparison.Ordinal) || type.StartsWith("GEOMETRY", StringComparison.Ordinal));
            if (type == "ARRAY") { type = elements[(table, Text(row, 17))] + "[]"; }
            string? value = row.GetValue(8) as string;
            string generation = generated ? "GENERATED AS " + Text(row, 10) : "ordinary column";
            if (full && row.GetValue(11) is string identity)
            {
                generation = $"GENERATED {identity} AS IDENTITY START {Text(row, 12)} INCREMENT {Text(row, 13)} " +
                    $"MIN {Text(row, 14)} MAX {Text(row, 15)} CYCLE {Text(row, 16)}";
            }
            table.Members.Add("column " + Text(row, 2), new(
                [type, Text(row, 7) == "YES" ? "NULL" : "NOT NULL", value is null ? NoDefault : "DEFAULT " + value, generation])
            {
                SqlOnly = sqlOnly,
                NonLiteralDefault = !full && value is not null && !IsLiteral(value)
            });
        }).ConfigureAwait(false);

        await ReadKeysAsync(ReadAsync, Table, names, full, token).ConfigureAwait(false);
        return catalog;

        Definition? Table(DatabaseRow row) => tables.GetValueOrDefault(Qualified(Text(row, 0), Text(row, 1)));

        async ValueTask ReadAsync(string query, Action<DatabaseRow> visit)
        {
            await using var rows = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token).ConfigureAwait(false);
            await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                visit(row);
            }
        }
    }

    private static string Text(DatabaseRow row, int index) => (string)row.GetValue(index)!;

    private static string DataType(DatabaseRow row)
    {
        string type = Text(row, 3);
        if (row.GetValue(4) is long length) { return FormattableString.Invariant($"{type}({length})"); }
        if (type == "NUMERIC" && row.GetValue(5) is long precision)
        { return FormattableString.Invariant($"{type}({precision}, {row.GetValue(6)})"); }
        return type;
    }

    // The schema planner accepts a literal or one numeric negation.
    private static bool IsLiteral(string value)
        => new SqlQueryParser().Parse("SELECT " + value) is SqlQueryStatement
        {
            SqlExpression: SqlSelectExpression { Columns: [{ Expression: SqlLiteralExpression or SqlUnaryExpression
                { Operator: SqlUnaryOperator.Negate, Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.Integer or SqlLiteralType.Float } } }] }
        };
}
