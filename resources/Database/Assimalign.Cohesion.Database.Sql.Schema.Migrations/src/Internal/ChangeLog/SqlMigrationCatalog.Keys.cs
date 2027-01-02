using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

internal sealed partial class SqlMigrationCatalog
{
    private static async ValueTask ReadKeysAsync(Func<string, Action<DatabaseRow>, ValueTask> read,
        Func<DatabaseRow, Definition?> tableFor, SqlDeclarationNames? names, bool full, CancellationToken token = default)
    {
        // The engine exposes primary keys and unfiltered unique indexes twice.
        // Read them once from INDEXES, which also has order and included columns.
        bool checkingLog = !full && names is null;
        var targets = new Dictionary<string, KeyTarget>(StringComparer.OrdinalIgnoreCase);
        var indexes = new Dictionary<(Definition Table, string Schema, string TableName, string Name), List<IndexColumn>>();
        await read("SELECT TABLE_SCHEMA, TABLE_NAME, INDEX_NAME, COLUMN_NAME, ORDINAL_POSITION, IS_UNIQUE, " +
            "IS_PRIMARY_KEY, PREDICATE, DIRECTION, NULL_PLACEMENT, IS_CLUSTERED FROM COHESION_SCHEMA.INDEXES", row =>
        {
            if (tableFor(row) is not { } table) { return; }
            var key = (table, Text(row, 0), Text(row, 1), Text(row, 2));
            if (!indexes.TryGetValue(key, out var keys)) { indexes.Add(key, keys = []); }
            keys.Add(new((long)row.GetValue(4)!, Text(row, 3), Text(row, 5) == "YES", Text(row, 6) == "YES",
                row.GetValue(7) as string, row.GetValue(8) as string, row.GetValue(9) as string, Text(row, 10) == "YES"));
        }).ConfigureAwait(false);
        foreach (var ((table, schema, tableName, index), columns) in indexes)
        {
            token.ThrowIfCancellationRequested();
            columns.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
            var first = columns[0];
            string? method = first.Direction is "DESC" ? null : first.Direction;
            bool constraint = first.Unique && first.Predicate is null;
            string prefix = first.Primary ? "PRIMARY KEY " : first.Unique ? "UNIQUE " : "";
            if (full && first.Clustered) { prefix += "CLUSTERED "; }
            if (method is not null) { prefix += method + " "; }
            var keys = columns.Where(c => c.Direction != "INCLUDE").Select(c =>
                Identifier(c.Name) + (c.Direction == "DESC" ? " DESC" : "") + (c.Nulls is null ? "" : " NULLS " + c.Nulls));
            string value = prefix + "(" + string.Join(", ", keys) + ")";
            var included = columns.Where(c => c.Direction == "INCLUDE").Select(c => Identifier(c.Name));
            if (columns[^1].Direction == "INCLUDE") { value += " INCLUDE (" + string.Join(", ", included) + ")"; }
            if (first.Predicate is { } predicate) { value += " WHERE " + (names?.OriginalExpression(predicate) ?? predicate); }
            bool sqlOnly = checkingLog && (method?.StartsWith("SPATIAL", StringComparison.Ordinal) == true ||
                columns.Any(c => table.SqlOnlyColumn(c.Name)) || UsesSqlOnlyColumn(table, first.Predicate));
            if (!constraint)
            {
                table.Members.Add("index " + index, new([value])
                {
                    SqlOnly = sqlOnly,
                    IndexAlias = full ? null : "constraint " + index
                });
                continue;
            }

            var keyColumns = columns.Where(c => c.Direction != "INCLUDE").Select(c => c.Name).ToArray();
            var kind = first.Primary ? SqlConstraintKind.PrimaryKey : SqlConstraintKind.Unique;
            table.Members.Add("constraint " + index, new([value])
            {
                SqlOnly = sqlOnly,
                GeneratedName = checkingLog && GeneratedName(index, kind),
                IndexAlias = full || first.Primary ? null : "index " + index
            });

            // REFERENTIAL_CONSTRAINTS gives only the schema and key name. Two
            // tables can share a key name. Never guess which one was meant.
            string key = Qualified(schema, index);
            string target = Qualified(names?.Schemas.GetValueOrDefault(schema) ?? schema, tableName);
            bool usesSqlOnly = checkingLog && keyColumns.Any(table.SqlOnlyColumn);
            targets[key] = targets.TryGetValue(key, out var previous)
                ? new(null, previous.SqlOnly && usesSqlOnly)
                : new($"{target} ({string.Join(", ", keyColumns.Select(Identifier))})", usesSqlOnly);
        }

        // The detail views omit TABLE_NAME. Both enumerate the same tables and constraints
        // in catalog order. Consume repeated names in that order, never as a cross join.
        var constraints = new Dictionary<string, Queue<(Definition? Table, string Suffix)>>(StringComparer.OrdinalIgnoreCase);
        await read("SELECT TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, CONSTRAINT_TYPE, IS_DEFERRABLE, INITIALLY_DEFERRED " +
            "FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_TYPE IN ('CHECK', 'FOREIGN KEY')", row =>
        {
            // Keep a slot even for a filtered table (including either history table).
            var table = tableFor(row);
            string key = Text(row, 3) + Qualified(Text(row, 0), Text(row, 2));
            string suffix = full && Text(row, 4) == "YES" ?
                Text(row, 5) == "YES" ? " DEFERRABLE INITIALLY DEFERRED" : " DEFERRABLE" : "";
            if (!constraints.TryGetValue(key, out var entries)) { constraints.Add(key, entries = new()); }
            entries.Enqueue((table, suffix));
        }).ConfigureAwait(false);
        if (constraints.Count == 0) { return; }
        await read("SELECT CONSTRAINT_SCHEMA, CONSTRAINT_NAME, CHECK_CLAUSE FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS", row =>
        {
            if (!constraints.TryGetValue("CHECK" + Qualified(Text(row, 0), Text(row, 1)), out var entries)) { return; }
            var (table, suffix) = entries.Dequeue();
            if (table is null) { return; }
            string clause = Text(row, 2);
            string name = Text(row, 1);
            table.Members.Add("constraint " + name, new([$"CHECK ({names?.OriginalExpression(clause) ?? clause}){suffix}"])
            {
                SqlOnly = checkingLog && UsesSqlOnlyColumn(table, clause),
                GeneratedName = checkingLog && GeneratedName(name, SqlConstraintKind.Check)
            });
        }).ConfigureAwait(false);
        if (constraints.Values.All(entries => entries.Count == 0)) { return; }

        var foreignKeys = new Dictionary<(Definition Table, string Name), SortedDictionary<long, string>>();
        await read("SELECT TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, COLUMN_NAME, ORDINAL_POSITION FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE", row =>
        {
            if (tableFor(row) is not { } table ||
                !constraints.ContainsKey("FOREIGN KEY" + Qualified(Text(row, 0), Text(row, 2)))) { return; }
            var key = (table, Text(row, 2));
            if (!foreignKeys.TryGetValue(key, out var columns)) { foreignKeys.Add(key, columns = new()); }
            columns.Add((long)row.GetValue(4)!, Text(row, 3));
        }).ConfigureAwait(false);
        await read("SELECT CONSTRAINT_SCHEMA, CONSTRAINT_NAME, UNIQUE_CONSTRAINT_SCHEMA, UNIQUE_CONSTRAINT_NAME, " +
            "UPDATE_RULE, DELETE_RULE, MATCH_OPTION FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS", row =>
        {
            string name = Text(row, 1);
            if (!constraints.TryGetValue("FOREIGN KEY" + Qualified(Text(row, 0), name), out var entries)) { return; }
            var (table, suffix) = entries.Dequeue();
            if (table is null) { return; }
            var columns = foreignKeys[(table, name)].Values;
            string source = string.Join(", ", columns.Select(Identifier));
            string keyName = "unknown key";
            KeyTarget resolved = default;
            bool sqlOnly = checkingLog && columns.Any(table.SqlOnlyColumn);
            if (row.GetValue(2) is string schema)
            {
                string key = Text(row, 3);
                resolved = targets.GetValueOrDefault(Qualified(schema, key));
                keyName = Qualified(names?.Schemas.GetValueOrDefault(schema) ?? schema, key);
                sqlOnly |= resolved.SqlOnly;
            }
            string match = Text(row, 6) == "NONE" ? "" : " MATCH " + Text(row, 6);
            string Reference(string target)
                => $"FOREIGN KEY ({source}) REFERENCES {target}{match} ON UPDATE {Text(row, 4)} ON DELETE {Text(row, 5)}{suffix}";
            table.Members.Add("constraint " + name, new([Reference(resolved.Reference ?? keyName)])
            {
                SqlOnly = sqlOnly,
                GeneratedName = checkingLog && GeneratedName(name, SqlConstraintKind.ForeignKey),
                ByKeyName = resolved.Reference is null ? null : Reference(keyName)
            });
        }).ConfigureAwait(false);
    }

    private static bool UsesSqlOnlyColumn(Definition table, string? text)
    {
        if (text is null) { return false; }
        bool matched = false;
        foreach (var token in new TokenLexer(text, SqlLanguageProfile.Instance.ToLexerOptions()))
        {
            if (token.Type == TokenType.Comment) { continue; }
            // Wait for the next token to distinguish a column from a function call.
            if (matched && token.Type != TokenType.LeftParen) { return true; }
            matched = token.Type switch
            {
                TokenType.Identifier => table.SqlOnlyColumn(token.Value.ToString()),
                TokenType.QuotedIdentifier => table.SqlOnlyColumn(token.Value[1..^1].ToString().Replace("\"\"", "\"", StringComparison.Ordinal)),
                _ => false
            };
        }
        return matched;
    }

    // SqlConstraintDeclaration.Name uses Kind_Table_Columns_Ordinal. Both the
    // table and the columns can have been renamed. PrimaryKey_Table also occurs.
    private static bool GeneratedName(string name, SqlConstraintKind kind)
    {
        string prefix = kind + "_";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || name.Length == prefix.Length) { return false; }
        if (kind == SqlConstraintKind.PrimaryKey) { return true; }
        int separator = name.LastIndexOf('_');
        var ordinal = name.AsSpan(separator + 1);
        return separator > prefix.Length && !(ordinal.Length > 1 && ordinal[0] == '0') &&
            int.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private readonly record struct KeyTarget(string? Reference, bool SqlOnly);

    private readonly record struct IndexColumn(long Ordinal, string Name, bool Unique, bool Primary,
        string? Predicate, string? Direction, string? Nulls, bool Clustered);
}
