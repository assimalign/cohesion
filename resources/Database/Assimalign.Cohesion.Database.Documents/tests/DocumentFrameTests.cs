using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentFrameTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: generated ROWS and RANGE boundaries match independent member folds")]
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
                    from range in new[] { false, true }
                    from start in DocumentFrameBound.Bounds
                    where start.Category < 4 && (!range || start.Category is 0 or 2)
                    from end in DocumentFrameBound.Bounds
                    where end.Category > 0 && end.Category >= start.Category && (!range || end.Category is 2 or 4)
                    select (isDescending, placement, range, start, end);
        foreach (var (descending, placement, range, start, end) in cases)
        {
            string order = $"{key} {(descending ? "DESC" : "ASC")} {placement}";
            string frame = $"{(range ? "RANGE" : "ROWS")} BETWEEN {start.Text} AND {end.Text}";

            // Act. ROW_NUMBER identifies the chosen permutation among tied peers.
            string grouping = placement == "NULLS LAST" ? " GROUP BY r.id,r.p,r.o,r.v" : "";
            var rows = await DocumentSubqueryTests.RowsAsync(session, $"SELECT r.id AS id,ROW_NUMBER() OVER base AS pos,{ordinary},{values},{distinct} " +
                $"FROM {source} AS r{grouping} WINDOW base AS (PARTITION BY {partition} ORDER BY {order}),w AS (base {frame})");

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
                for (int current = 0; current < items.Length; current++)
                {
                    var row = orderedRows[current];
                    int first = range ? Array.FindIndex(items, x => x.Order == items[current].Order) : current;
                    int last = range ? Array.FindLastIndex(items, x => x.Order == items[current].Order) : current;
                    var members = items.Where((_, i) => start.Includes(i, first, true) && end.Includes(i, last, false)).ToArray();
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
}
