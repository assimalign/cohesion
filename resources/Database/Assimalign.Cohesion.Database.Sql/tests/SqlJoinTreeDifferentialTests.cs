using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Compares the bag of physical columns and any merged key with an independent nested loop.
/// Each input has a non-NULL marker to distinguish its NULL key from a missing row.
/// </summary>
public sealed class SqlJoinTreeDifferentialTests
{
    private static readonly (int Id, int? Key)[][] _tables =
    [
        [(1, null), (2, 1), (2, 1), (3, 2)],
        [(1, 1), (2, 1), (3, null), (4, 3)],
        [(1, 2), (2, 1), (3, null)],
        [(1, 3), (2, 2), (3, 2), (4, null)],
        [(1, 1), (2, null), (3, 3)],
        [(1, null), (2, 2), (2, 2)],
    ];

    [Theory(DisplayName = "Cohesion Test [Sql] - Join trees agree with three-valued nested loops")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Execute_RandomTrees_ShouldReturnEveryMatchAndExtension(bool indexed, bool small)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-trees",
            new() { StatementMemoryBudget = small ? 8192 : 64 << 20 });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        for (int i = 0; i < _tables.Length; i++)
        {
            string values = string.Join(',', _tables[i].Select(row =>
                $"({row.Id},{row.Key?.ToString(CultureInfo.InvariantCulture) ?? "NULL"})"));
            await ExecuteAsync($"CREATE TABLE t{i}(id INT NOT NULL, k INT)");
            await ExecuteAsync($"INSERT INTO t{i} VALUES {values}");
            if (indexed) { await ExecuteAsync($"CREATE INDEX ix{i} ON t{i}(k)"); }
        }

        // Act / Assert. The same seeds give the same joins for all four configurations.
        int completed = 0;
        foreach (int seed in new[] { 17891, 39023 })
        {
            var random = new Random(seed);
            for (int sample = 0; sample < 1024; sample++)
            {
                int count = random.Next(2, _tables.Length + 1);
                var tree = Generate(random, 0, count, allUsing: sample % 6 == 0);
                var rows = Evaluate(tree, count).ToList();
                var term = Condition(random, random.Next(count), random.Next(count), random.Next(count));
                string columns = string.Join(',', Enumerable.Range(0, count).Select(i => $"t{i}.id,t{i}.k"));
                bool filterKey = tree.Merged is not null && random.Next(2) == 0;
                foreach (bool filter in new[] { false, true })
                {
                    var expected = rows.Where(row => !filter ||
                            (filterKey ? tree.Merged!.Read(row) == 1 : term.Test(row) == true))
                        .Select(row => string.Join(',', row) +
                            (tree.Merged is null ? "" : $",{tree.Merged.Read(row)}"))
                        .Order(StringComparer.Ordinal).ToArray();
                    var statements = new HashSet<string>();
                    foreach (var form in new[] { Form.Written, Form.Swapped, Form.Grouped, Form.Using })
                    {
                        string? key = tree.Merged is null ? null : form == Form.Using ? "k" : tree.Merged.Sql;
                        string select = columns + (key is null ? "" : "," + key);
                        string where = filterKey ? $"{key} = 1" : term.Sql;
                        string sql = $"SELECT {select} FROM {Render(tree, form)}" +
                            (filter ? " WHERE " + where : "");
                        if (!statements.Add(sql)) { continue; }
                        string message = $"Seed {seed}, sample {sample}, indexed={indexed}, small={small}\n{sql}";
                        try
                        {
                            var actual = await ReadAsync(session, sql);
                            actual.ShouldBe(expected, message);
                            completed++;
                        }
                        catch (DatabaseException error)
                        {
                            small.ShouldBeTrue(message + "\n" + error.Message);
                            error.Diagnostics.ShouldHaveSingleItem(message).Code.ShouldBe("CS05067", message);
                        }
                    }
                }
            }
        }
        completed.ShouldBeGreaterThan(0);

        async Task ExecuteAsync(string sql)
            => (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None))
                .Status.ShouldBe(DatabaseResultStatus.Success);
    }

    private static async Task<string[]> ReadAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql,
            cancellationToken: CancellationToken.None);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
        }
        return rows.Order(StringComparer.Ordinal).ToArray();
    }

    private enum Form { Written, Swapped, Grouped, Using }
    private enum Kind { Inner, Left, Right, Full, Cross }
    private sealed record Value(string Sql, Func<int?[], int?> Read);
    private sealed record Term(string Sql, Func<int?[], bool?> Test);
    private abstract record Tree(Value? Merged);
    private sealed record Table(int Number) : Tree(Column(Number));
    private sealed record Join(Tree Left, Tree Right, Kind Kind, Term? On, Value? Key) : Tree(Key);

    private static Value Column(int i) => new($"t{i}.k", row => row[2 * i + 1]);

    private static Tree Generate(Random random, int start, int end, bool allUsing)
    {
        if (end == start + 1) { return new Table(start); }
        int split = random.Next(start + 1, end);
        var left = Generate(random, start, split, allUsing);
        var right = Generate(random, split, end, allUsing);
        var kind = (Kind)random.Next(allUsing ? 4 : 5);
        if (kind == Kind.Cross) { return new Join(left, right, kind, null, null); }

        // USING is legal when each side exposes one key. Its ON spelling uses the
        // preserved column or COALESCE explicitly, including at the next join up.
        if (left.Merged is { } x && right.Merged is { } y && (allUsing || random.Next(3) == 0))
        {
            var key = kind switch
            {
                Kind.Right => y,
                Kind.Full => new Value($"COALESCE({x.Sql},{y.Sql})", row => x.Read(row) ?? y.Read(row)),
                _ => x,
            };
            return new Join(left, right, kind, Equal(x, y), key);
        }

        int a = random.Next(start, split), b = random.Next(split, end);
        var equality = Equal(Column(a), Column(b));
        var test = Condition(random, a, b, random.Next(start, end));
        // FULL always has an equality across its two children, optionally with a residual.
        var on = random.Next(3) switch
        {
            0 => equality,
            1 when kind != Kind.Full => test,
            _ => Combine(equality, test, or: false),
        };
        return new Join(left, right, kind, on, null);
    }

    private static Term Condition(Random random, int a, int b, int c)
    {
        int[] tables = [a, b, c];
        Value Pick() => Column(tables[random.Next(3)]);
        Term Atom()
        {
            var x = Pick();
            int number = random.Next(1, 4);
            var y = random.Next(2) == 0 ? Pick()
                : new Value(number.ToString(CultureInfo.InvariantCulture), _ => number);
            return random.Next(4) switch
            {
                0 => new($"{x.Sql} IS NULL", row => x.Read(row) is null),
                1 => new($"{x.Sql} IS DISTINCT FROM {y.Sql}", row => x.Read(row) != y.Read(row)),
                2 => new($"{x.Sql} < {y.Sql}", row =>
                    x.Read(row) is int l && y.Read(row) is int r ? l < r : null),
                _ => Equal(x, y),
            };
        }
        var result = Atom();
        for (int i = random.Next(3); i > 0; i--)
        {
            result = Combine(result, Atom(), random.Next(2) == 0);
        }
        return result;
    }

    private static Term Equal(Value x, Value y) => new($"{x.Sql} = {y.Sql}", row =>
        x.Read(row) is int l && y.Read(row) is int r ? l == r : null);

    // Nullable Boolean & and | implement SQL AND and OR, including UNKNOWN.
    private static Term Combine(Term x, Term y, bool or) => or
        ? new($"({x.Sql} OR {y.Sql})", row => x.Test(row) | y.Test(row))
        : new($"({x.Sql} AND {y.Sql})", row => x.Test(row) & y.Test(row));

    private static string Render(Tree tree, Form form, bool rightChild = false)
    {
        if (tree is Table table) { return $"t{table.Number}"; }
        var join = (Join)tree;
        bool swap = form == Form.Swapped && join.Kind == Kind.Right;
        string left = Render(swap ? join.Right : join.Left, form);
        string right = Render(swap ? join.Left : join.Right, form, rightChild: true);
        string kind = swap ? "LEFT" : join.Kind.ToString().ToUpperInvariant();
        string condition = form == Form.Using && join.Merged is not null
            ? " USING (k)" : join.On is null ? "" : " ON " + join.On.Sql;
        string sql = $"{left} {kind} JOIN {right}{condition}";
        return rightChild || form == Form.Grouped ? $"({sql})" : sql;
    }

    // The two children occupy disjoint slots. A missing partner leaves its slots empty.
    private static IEnumerable<int?[]> Evaluate(Tree tree, int count)
    {
        if (tree is Table table)
        {
            foreach (var (id, key) in _tables[table.Number])
            {
                var row = new int?[2 * count];
                row[2 * table.Number] = id;
                row[2 * table.Number + 1] = key;
                yield return row;
            }
            yield break;
        }
        var join = (Join)tree;
        var right = Evaluate(join.Right, count).ToList();
        var matched = new bool[right.Count];
        foreach (var left in Evaluate(join.Left, count))
        {
            bool found = false;
            for (int i = 0; i < right.Count; i++)
            {
                var pair = (int?[])left.Clone();
                for (int j = 0; j < pair.Length; j++) { pair[j] ??= right[i][j]; }
                if (join.On is not null && join.On.Test(pair) != true) { continue; }
                matched[i] = found = true;
                yield return pair;
            }
            if (!found && join.Kind is Kind.Left or Kind.Full) { yield return left; }
        }
        if (join.Kind is Kind.Right or Kind.Full)
        {
            for (int i = 0; i < right.Count; i++)
            {
                if (!matched[i]) { yield return right[i]; }
            }
        }
    }
}
