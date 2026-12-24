using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Writes one row, or inserts several rows of a table.
/// </summary>
/// <param name="Row">The row, or the first one of several.</param>
/// <param name="Text">The statement.</param>
/// <param name="Parameters">The values in the statement.</param>
/// <param name="ExpectedCount">How many rows it has to change at least.</param>
internal sealed record SqlSaveStatement(SqlRowChange Row, string Text, QueryStatement Parameters, int ExpectedCount)
{
    // The database needs the same time for each row in larger statements. A row has at most 8 KiB, so all of them fit in
    // a request, which can have 16 MiB.
    private const int maxRows = 500;

    /// <summary>
    /// Writes the statements for some rows.
    /// </summary>
    /// <param name="rows">The rows in the order to send them.</param>
    /// <returns>The statements in their order. Each one takes a request.</returns>
    public static IReadOnlyList<SqlSaveStatement> Create(IReadOnlyList<SqlRowChange> rows)
    {
        List<SqlSaveStatement> statements = [];
        int first = 0;
        while (first < rows.Count)
        {
            SqlRowChange row = rows[first];
            int count = 1;
            while (row.Action == SqlRowAction.Insert && count < maxRows && first + count < rows.Count
                && rows[first + count] is { Action: SqlRowAction.Insert } next && next.Table.Place == row.Table.Place)
            {
                count++;
            }

            statements.Add(Create([.. rows.Skip(first).Take(count)]));
            first += count;
        }

        return statements;
    }

    public SqlCommand CreateCommand() => Parameters.CreateCommand(Text);

    private static SqlSaveStatement Create(SqlRowChange[] rows)
    {
        QueryStatement parameters = new();
        SqlRowChange row = rows[0];
        string table = QueryStatement.Quote(row.Table.Name);
        string text = row.Action switch
        {
            SqlRowAction.Delete => $"DELETE FROM {table} WHERE {GetCondition()}",
            SqlRowAction.Update => $"UPDATE {table} SET {string.Join(", ", row.Values.Select(Compare))} WHERE {GetCondition()}",
            _ => $"INSERT INTO {table} {GetValues()}{(row.Action == SqlRowAction.Merge ? GetMerge() : "")}"
        };
        return new SqlSaveStatement(row, text, parameters, row.IsExpected ? rows.Length : 0);

        string GetCondition() => string.Join(" AND ", row.Key.Select(part => Compare(new(part.Column, part.Value))));

        string Compare(KeyValuePair<string, object?> column) => $"{QueryStatement.Quote(column.Key)} = {parameters.AddParameter(column.Value)}";

        string GetValues()
        {
            var values = rows.Select(row => row.Values.Concat(row.Key.Select(part => KeyValuePair.Create(part.Column, part.Value)))
                .ToDictionary(StringComparer.OrdinalIgnoreCase)).ToArray();
            // Rows of one table can have different columns, when some of them have a part that others do not have.
            string[] columns = [.. rows.SelectMany(row => row.Key.Select(part => part.Column).Concat(row.Values.Keys)).Distinct(StringComparer.OrdinalIgnoreCase)];
            var lines = values.Select(line => $"({string.Join(", ", columns.Select(column
                => line.TryGetValue(column, out object? value) ? parameters.AddParameter(value) : "DEFAULT"))})");
            return $"({string.Join(", ", columns.Select(QueryStatement.Quote))}) VALUES {string.Join(", ", lines)}";
        }

        string GetMerge() => $" ON CONFLICT ({string.Join(", ", row.Key.Select(part => QueryStatement.Quote(part.Column)))}) DO UPDATE SET "
            + string.Join(", ", row.Values.Keys.Select(QueryStatement.Quote).Select(column => $"{column} = EXCLUDED.{column}"));
    }
}
