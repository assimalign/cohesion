using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentFrameTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: all units and exclusions match independent member folds and forced restarts")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(28)]
    public async Task Execute_GeneratedFrames_ShouldMatchBruteForceAsync(int count)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-oracle", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var data = DocumentFrameItem.Generate(count);
        string source = "[" + string.Join(",", data.Select(item => item.Literal())) + "]";
        const string key = "CASE WHEN r.o = 1 AND r.id % 2 = 0 THEN LENGTH('x') ELSE r.o END";
        const string partition = "CASE WHEN r.p = 0 AND r.id % 2 = 0 THEN LENGTH('') ELSE r.p END";
        const string ordinary = "COUNT(*) OVER w AS a,COUNT(r.v) OVER w AS b,SUM(r.v) OVER w AS c," +
            "AVG(r.v) OVER w AS d,MIN(r.v) OVER w AS e,MAX(r.v) OVER w AS f,ARRAY_AGG(r.v) OVER w AS g," +
            "BOOL_AND(r.v > 0) OVER w AS h,BOOL_OR(r.v > 0) OVER w AS i,EVERY(r.v > 0) OVER w AS j," +
            "STDDEV(r.v) OVER w AS k,VARIANCE(r.v) OVER w AS l";
        const string values = "RATIO_TO_REPORT(r.v) OVER w AS m," +
            "FIRST_VALUE(r.v) RESPECT NULLS OVER w AS n,LAST_VALUE(r.v) RESPECT NULLS OVER w AS o," +
            "NTH_VALUE(r.v,2) FROM FIRST RESPECT NULLS OVER w AS p,NTH_VALUE(r.v,2) FROM LAST RESPECT NULLS OVER w AS q," +
            "FIRST_VALUE(r.v) IGNORE NULLS OVER w AS s,LAST_VALUE(r.v) IGNORE NULLS OVER w AS t," +
            "NTH_VALUE(r.v,2) FROM FIRST IGNORE NULLS OVER w AS u,NTH_VALUE(r.v,2) FROM LAST IGNORE NULLS OVER w AS v," +
            "LAG(r.v,2,-99) IGNORE NULLS OVER base AS prev,LEAD(r.v,2,-99) IGNORE NULLS OVER base AS nxt";
        string distinct = string.Join(",", new[] { "COUNT(r.v)", "SUM(r.v)", "AVG(r.v)", "MIN(r.v)", "MAX(r.v)", "ARRAY_AGG(r.v)",
            "BOOL_AND(r.v > 0)", "BOOL_OR(r.v > 0)", "EVERY(r.v > 0)", "STDDEV(r.v)", "VARIANCE(r.v)" }
            .Select((call, index) => call.Replace("(", "(DISTINCT ", StringComparison.Ordinal) + " OVER w AS distinct" + index));
        var cases = from isDescending in count < 2 ? new[] { false } : new[] { false, true }
                    from placement in count < 2 ? new[] { "" } : new[] { "", "NULLS FIRST", "NULLS LAST" }
                    from unit in new[] { "ROWS", "RANGE", "GROUPS" }
                    from exclusion in new[] { "NO OTHERS", "CURRENT ROW", "GROUP", "TIES" }
                    let bounds = unit == "RANGE" ? DocumentFrameBound.RangeBounds : DocumentFrameBound.Bounds
                    from start in bounds
                    where start.Category < 4
                    from end in bounds
                    where end.Category > 0 && end.Category >= start.Category
                    select (isDescending, placement, unit, exclusion, start, end);
        foreach (var (descending, placement, unit, exclusion, start, end) in cases)
        {
            string order = $"{key} {(descending ? "DESC" : "ASC")} {placement}";
            string frame = $"{unit} BETWEEN {start.Text} AND {end.Text} EXCLUDE {exclusion}";

            // Act. ROW_NUMBER identifies the chosen permutation among tied peers.
            string grouping = placement == "NULLS LAST" ? " GROUP BY r.id,r.p,r.o,r.v" : "";
            string query = $"SELECT r.id AS id,ROW_NUMBER() OVER base AS pos,{ordinary},{values},{distinct} " +
                $"FROM {source} AS r{grouping} WINDOW base AS (PARTITION BY {partition} ORDER BY {order}),w AS (base {frame})";
            var rows = await DocumentSubqueryTests.RowsAsync(session, query);
            int forced = 0;
            database.SkipWindowCharge = charge =>
            {
                if (charge != DocumentWindowCharge.ForceRestart) { return false; }
                forced++;
                return true;
            };
            try
            {
                var replay = await DocumentSubqueryTests.RowsAsync(session, query);
                replay.Count.ShouldBe(count);
                for (int i = 0; i < count; i++) { VerifySameRow(rows[i], replay[i], frame); }
            }
            finally { database.SkipWindowCharge = null; }
            if (count > 0) { forced.ShouldBeGreaterThan(0, frame); }
            else { forced.ShouldBe(0, frame); } // No partition to fold in either execution.

            // Assert. Membership is a predicate over every possible candidate, independent of clamping or incremental state.
            rows.Count.ShouldBe(count);
            foreach (var group in rows.GroupBy(row => data[row.GetInt32(0)].Partition))
            {
                var orderedRows = group.OrderBy(row => row.GetInt64(1)).ToArray();
                var items = orderedRows.Select(row => data[row.GetInt32(0)]).ToArray();
                bool nullsFirst = placement == "NULLS FIRST" || placement.Length == 0 && !descending;
                var expectedKeys = data.Where(item => item.Partition == group.Key)
                    .OrderBy(item => item.Order < 0 == nullsFirst ? 0 : 1)
                    .ThenBy(item => descending ? -item.Order : item.Order).Select(item => item.Order);
                items.Select(item => item.Order).ShouldBe(expectedKeys, order);
                var peerGroups = items.Select(item => item.Order).Distinct().ToList();
                var groups = items.Select(item => peerGroups.IndexOf(item.Order)).ToArray();
                for (int current = 0; current < items.Length; current++)
                {
                    var row = orderedRows[current];
                    bool empty = unit == "RANGE" && items[current].Order == DocumentFrameItem.TextKey &&
                        (start.Category is 1 or 3 || end.Category is 1 or 3);
                    var members = items.Where((_, i) => !empty &&
                        start.Includes(unit, items, groups, i, current, descending, true) &&
                        end.Includes(unit, items, groups, i, current, descending, false) && (exclusion switch
                        {
                            "CURRENT ROW" => i != current,
                            "GROUP" => groups[i] != groups[current],
                            "TIES" => i == current || groups[i] != groups[current],
                            _ => true
                        })).ToArray();
                    var numbers = members.Where(x => x.Number.HasValue).Select(x => x.Value).ToArray();
                    decimal? sum = numbers.Length == 0 ? null : numbers.Sum();
                    row.GetValue(2).ShouldBe((long)members.Length, frame);
                    VerifyAggregates(3, false);
                    VerifyAggregates(25, true);
                    void VerifyAggregates(int column, bool unique)
                    {
                        var admitted = unique ? numbers.Distinct().ToArray() : numbers;
                        decimal? total = admitted.Length == 0 ? null : admitted.Sum();
                        decimal? average = total / admitted.Length;
                        bool? every = admitted.Length == 0 ? null : admitted.All(n => n > 0);
                        decimal? variance = admitted.Length switch
                        {
                            0 => null, 1 => 0m, _ => (admitted.Sum(n => n * n) * admitted.Length - total * total) /
                                (admitted.Length * (admitted.Length - 1))
                        };
                        row.GetValue(column).ShouldBe((long)admitted.Length, frame);
                        row.GetValue(column + 1).ShouldBe(total, frame);
                        row.GetValue(column + 2).ShouldBe(average, frame);
                        row.GetValue(column + 3).ShouldBe(admitted.Length == 0 ? null : (decimal?)admitted.Min(), frame);
                        row.GetValue(column + 4).ShouldBe(admitted.Length == 0 ? null : (decimal?)admitted.Max(), frame);
                        var listed = members.Where(x => x.ValueKind != 0).Select(x => x.Number).ToArray();
                        if (unique) { listed = listed.Distinct().ToArray(); }
                        if (listed.Length == 0) { row.IsNull(column + 5).ShouldBeTrue(frame); }
                        else
                        {
                            row.GetValue(column + 5).ShouldBeOfType<JsonElement>().EnumerateArray()
                                .Select(x => x.ValueKind == JsonValueKind.Null ? null : (decimal?)x.GetDecimal()).ShouldBe(listed, frame);
                        }
                        row.GetValue(column + 6).ShouldBe(every, frame);
                        row.GetValue(column + 7).ShouldBe(admitted.Length == 0 ? null : (bool?)admitted.Any(n => n > 0), frame);
                        row.GetValue(column + 8).ShouldBe(every, frame);
                        if (variance.HasValue)
                        {
                            Math.Abs(row.GetDouble(column + 9) - Math.Sqrt((double)variance.Value)).ShouldBeLessThan(1e-13, frame);
                        }
                        else { row.IsNull(column + 9).ShouldBeTrue(frame); }
                        row.GetValue(column + 10).ShouldBe(variance, frame);
                    }
                    row.GetValue(14).ShouldBe(sum == 0m ? null : items[current].Number / sum, frame);
                    var respected = members.Select(x => x.Number).ToArray();
                    var valued = numbers.Cast<decimal?>().ToArray();
                    foreach (var (column, candidates) in new[] { (15, respected), (19, valued) })
                    {
                        decimal?[] expected = [candidates.FirstOrDefault(), candidates.LastOrDefault(), candidates.ElementAtOrDefault(1),
                            candidates.Reverse().ElementAtOrDefault(1)];
                        for (int j = 0; j < expected.Length; j++)
                        {
                            row.GetValue(column + j).ShouldBe(expected[j], frame);
                            row.IsMissing(column + j).ShouldBeFalse(frame);
                        }
                    }
                    row.GetValue(23).ShouldBe(items.Take(current).Reverse().Where(x => x.Number.HasValue)
                        .Select(x => x.Value).Skip(1).FirstOrDefault(-99m), frame);
                    row.GetValue(24).ShouldBe(items.Skip(current + 1).Where(x => x.Number.HasValue)
                        .Select(x => x.Value).Skip(1).FirstOrDefault(-99m), frame);
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - RANGE offsets distinguish unknown keys and other nonnumeric JSON types")]
    public async Task Execute_NonnumericRangeKeys_ShouldRespectUnboundedSidesAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("range-types", new());
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT COUNT(*) OVER lo AS suffix,COUNT(*) OVER hi AS prefix,RATIO_TO_REPORT(1) OVER lo AS share " +
            "FROM [{i:0},{i:1,k:NULL},{i:2,k:false},{i:3,k:1},{i:4,k:2},{i:5,k:'s'},{i:6,k:[0]},{i:7,k:{a:1}}] AS r " +
            "WINDOW w AS (ORDER BY r.k),lo AS (w RANGE BETWEEN 1 PRECEDING AND UNBOUNDED FOLLOWING)," +
            "hi AS (w RANGE BETWEEN UNBOUNDED PRECEDING AND 1 FOLLOWING) ORDER BY r.i";

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, query);

        // Assert
        rows.Select(row => row.GetInt64(0)).ShouldBe(new long[] { 8, 7, 0, 5, 5, 0, 0, 0 });
        rows.Select(row => row.GetInt64(1)).ShouldBe(new long[] { 1, 2, 0, 5, 5, 0, 0, 0 });
        rows.Select(row => row.GetValue(2)).ShouldBe(new object?[] { 1m / 8, 1m / 7, null, 1m / 5, 1m / 5, null, null, null });
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving sums retain decimal representation and sequential rounding")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_MixedNumericFrames_ShouldMatchSequentialDecimalBitsAsync(bool force)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("decimal-window", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        object[] inputs = [1.00m, 9L, 0.125d, -9L, 10000000000000000000000000000m, 0.1m,
            -10000000000000000000000000000m, -0.125d, 1.0m, new decimal(0, 0, 0, true, 3)];
        var parameters = inputs.Select((value, i) => KeyValuePair.Create("p" + i, (object?)value)).ToDictionary();
        string argument = "CASE i " + string.Join(" ", Enumerable.Range(0, inputs.Length).Select(i => $"WHEN {i} THEN @p{i}")) + " END";
        string query = $"SELECT i AS n,SUM({argument}) OVER w AS s,AVG({argument}) OVER w AS a " +
            "FROM [0,1,2,3,4,5,6,7,8,9] AS i WINDOW w AS (ORDER BY i ROWS BETWEEN 2 PRECEDING AND 2 FOLLOWING EXCLUDE CURRENT ROW) ORDER BY i";
        int checks = 0;
        database.SkipWindowCharge = charge =>
        {
            if (charge != DocumentWindowCharge.ForceRestart) { return false; }
            checks++;
            return force;
        };

        // Act / Assert. An input can leave for its own output row and re-enter on the next.
        try
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, CancellationToken.None);
            int position = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                var members = inputs.Where((_, i) => i != position && Math.Abs(i - position) <= 2)
                    .Select(value => Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                decimal sum = members.Aggregate(0m, (accumulator, value) => accumulator + value);
                SameDecimalBits(row.GetValue(1).ShouldBeOfType<decimal>(), sum).ShouldBeTrue($"SUM at {position}");
                SameDecimalBits(row.GetValue(2).ShouldBeOfType<decimal>(), sum / members.Length).ShouldBeTrue($"AVG at {position}");
                position++;
            }
            position.ShouldBe(inputs.Length);
            checks.ShouldBeGreaterThan(0);
        }
        finally { database.SkipWindowCharge = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Moving extrema retain the first equal value across JSON types")]
    public async Task Execute_MixedJsonExtrema_ShouldMatchFirstOrderedMemberAsync()
    {
        // Arrange. The ranks encode JSON collation independently of the engine comparer.
        string[] literals = ["{a:1}", "[2]", "'s'", "2", "1.0", "1", "false", "true", "NULL", "[1]", "{a:0}"];
        int[] ranks = [8, 6, 4, 3, 2, 2, 0, 1, -1, 5, 7];
        string source = "[" + string.Join(",", literals.Select((v, i) => $"{{i:{i},v:{v}}}")) + "]";
        const string argument = "CASE WHEN r.i = 5 THEN LENGTH('x') ELSE r.v END";
        string query = $"SELECT MIN({argument}) OVER w AS lo, MAX(DISTINCT {argument}) OVER w AS hi FROM {source} AS r " +
            "WINDOW w AS (ORDER BY r.i ROWS BETWEEN 2 PRECEDING AND 2 FOLLOWING EXCLUDE CURRENT ROW) ORDER BY r.i";
        await using var engine = DocumentDatabaseEngine.Create("extrema-window", new());
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, query);
        int checks = 0;
        db.SkipWindowCharge = charge =>
        {
            if (charge != DocumentWindowCharge.ForceRestart) { return false; }
            checks++;
            return true;
        };
        try
        {
            var restarted = await DocumentSubqueryTests.RowsAsync(session, query);
            rows.Count.ShouldBe(literals.Length);
            restarted.Count.ShouldBe(rows.Count);
            for (int current = 0; current < rows.Count; current++)
            {
                VerifySameRow(rows[current], restarted[current], $"extrema at {current}");
                var members = Enumerable.Range(0, literals.Length)
                    .Where(i => i != current && Math.Abs(i - current) <= 2 && ranks[i] >= 0);
                Check(0, members.OrderBy(i => ranks[i]).First());
                Check(1, members.OrderByDescending(i => ranks[i]).First());

                void Check(int column, int member)
                {
                    object? actual = rows[current].GetValue(column);
                    switch (member)
                    {
                        case 0: case 10: actual.ShouldBeOfType<JsonElement>().GetProperty("a").GetInt32().ShouldBe(member == 0 ? 1 : 0); break;
                        case 1: case 9: actual.ShouldBeOfType<JsonElement>()[0].GetInt32().ShouldBe(member == 1 ? 2 : 1); break;
                        case 2: actual.ShouldBe("s"); break;
                        case 3: case 4: actual.ShouldBeOfType<decimal>().ShouldBe(member == 3 ? 2m : 1m); break;
                        case 5: actual.ShouldBeOfType<long>().ShouldBe(1L); break;
                        default: actual.ShouldBeOfType<bool>().ShouldBe(member == 7); break;
                    }
                }
            }
            checks.ShouldBeGreaterThan(0);
        }
        finally { db.SkipWindowCharge = null; }
    }

    private static void VerifySameRow(DatabaseRow expected, DatabaseRow actual, string frame)
    {
        for (int i = 0; i < expected.FieldCount; i++)
        {
            object? left = expected.GetValue(i), right = actual.GetValue(i);
            bool equal = left switch
            {
                decimal number => right is decimal other && SameDecimalBits(number, other),
                double number => right is double other && BitConverter.DoubleToInt64Bits(number) == BitConverter.DoubleToInt64Bits(other),
                JsonElement json => right is JsonElement other && json.GetRawText() == other.GetRawText(),
                _ => Equals(left, right)
            };
            if (!equal) { equal.ShouldBeTrue($"{frame}, column {i}, incremental {left}, restart {right}"); }
            actual.IsMissing(i).ShouldBe(expected.IsMissing(i), frame);
        }
    }

    private static bool SameDecimalBits(decimal left, decimal right)
    {
        Span<int> a = stackalloc int[4];
        Span<int> b = stackalloc int[4];
        decimal.GetBits(left, a);
        decimal.GetBits(right, b);
        return a.SequenceEqual(b);
    }
}
