using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Reads each join of a plan as one line.
/// </summary>
/// <remarks>
/// The line names the tables in the order of the join. "scan" reads the whole table, "by" names the index that finds its rows and "key" is the
/// primary key, "listed keys" are those that another table gives, "hash" and "loop" keep its rows, "value" keeps them by the value of the
/// enclosing row, "for each row" is a second input that runs once for each row of the first one, and "rows" is an input that is no table.
/// "bound" is a join that is not searched, "greedy" one of more than eight tables. After a run a hash is "(file)" when its rows went to a
/// temporary file and "(unused)" when it did not fit. Behind ">>" stands the order that took the place of the first one then, with the names of
/// the tables and the number of runs when there was more than one.
/// </remarks>
internal static class JoinPlan
{
    /// <summary>
    /// Reads the plan of a statement.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="sql">The statement.</param>
    /// <returns>The joins of the plan, in the order of EXPLAIN.</returns>
    internal static Task<string> ReadAsync(SqlDatabaseSession session, string sql) => ReadPlanAsync(session, "EXPLAIN " + sql);

    /// <summary>
    /// Runs a statement and reads the plan that ran.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="sql">The statement.</param>
    /// <returns>The joins of the plan, in the order of EXPLAIN ANALYZE.</returns>
    internal static Task<string> RunAsync(SqlDatabaseSession session, string sql) => ReadPlanAsync(session, "EXPLAIN ANALYZE " + sql);

    private static async Task<string> ReadPlanAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var nodes = new List<string[]>();
        await foreach (var row in result.GetRowsAsync())
        { nodes.Add([.. Enumerable.Range(0, 6).Select(column => Convert.ToString(row.GetValue(column), CultureInfo.InvariantCulture) ?? "")]); }
        return string.Join(" + ", nodes.Where(static node => node[5].Contains("chosen_order=", StringComparison.Ordinal)).Select(Join));

        // A step is a child of its join, and the read of its table is a child of the step.
        string[][] Children(string[] parent) => [.. nodes.Where(node => node[1] == parent[0])];

        string Join(string[] join)
        {
            string[] order = Value(join, "chosen_order=").Split(['(', ',', ')'], StringSplitOptions.RemoveEmptyEntries);
            string[][] steps = [.. Children(join).Where(static node => node[2] != "WrittenOrder")];
            if (steps[0][2] == "LateralLoop") { steps = [Children(steps[0])[0], steps[0]]; }
            string search = join[5].Contains("search_method=greedy", StringComparison.Ordinal) ? "greedy: "
                : Value(join, "join_search=") == "bound" ? "bound: " : "";
            string text = search + string.Join(", ", order.Select((table, i) => $"{table} {(i == 0 ? Read(steps[0]) : Method(steps[i]))}"));
            foreach (string[] written in Children(join).Where(static node => node[2] == "WrittenOrder"))
            {
                string runs = Value(written, "runs=");
                text += $" >> {(runs == "1" ? "" : runs + " runs: ")}" + string.Join(", ", Children(written).Select((step, i) =>
                    i == 0 ? $"{Table(step)} {Read(step)}" : $"{Table(Children(step)[0])} {Method(step)}"));
            }
            return text;
        }

        string Method(string[] step)
        {
            if (step[2] == "LateralLoop") { return "for each row"; }
            string read = Read(Children(step)[0]), own = read == "scan" ? "" : " " + read;
            string status = step[5].Contains("hash_status=spilled", StringComparison.Ordinal) ? " (file)"
                : step[5].Contains("hash_status=not_used", StringComparison.Ordinal) ? " (unused)" : "";
            return step[5].Split("; ")[1] switch { "IndexNestedLoop" => read, "HashJoin" => "hash" + own + status, _ => "loop" + own };
        }

        static string Table(string[] read) => read[3].Length == 0 ? "rows" : read[3][(read[3].IndexOf('.', StringComparison.Ordinal) + 1)..];

        static string Value(string[] node, string name) => node[5].Split("; ").First(text => text.StartsWith(name, StringComparison.Ordinal))[name.Length..];

        static string Read(string[] node) => node[2] switch
        {
            "TableScan" => "scan",
            "KeyedTableScan" => "by value",
            "IndexOnlyScan" when node[5].Contains("keeps_rows=", StringComparison.Ordinal) => "by value",
            "IndexOnlyScan" when node[5].Contains("; keys=", StringComparison.Ordinal) => "by listed keys",
            "IndexOnlyScan" when node[5].Length == 0 || node[5][0] == ';' => "scan",
            "IndexOnlyScan" or "IndexSeek" => "by " + (node[4].StartsWith("PrimaryKey_", StringComparison.Ordinal) ? "key" : node[4]),
            "KeyListSeek" => "by listed keys",
            _ => "rows",
        };
    }
}
