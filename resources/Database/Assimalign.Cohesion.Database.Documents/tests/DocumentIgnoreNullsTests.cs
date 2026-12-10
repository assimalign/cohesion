using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentIgnoreNullsTests
{
    private readonly ITestOutputHelper _output;

    public DocumentIgnoreNullsTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Documents] - IGNORE NULLS: randomized partitions and frames match a scan")]
    public async Task Execute_RandomFramesAndNavigation_ShouldMatchScanAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ignore-scan", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var random = new Random(180502);
        for (int sample = 0; sample < 300; sample++)
        {
            var input = Enumerable.Range(0, random.Next(1, 20)).Select(id =>
                (Id: id, Key: random.Next(5), Kind: random.Next(3), Number: random.Next(-10, 11))).ToArray();
            string source = "[" + string.Join(",", input.Select(x => $"{{id:{x.Id},k:{x.Key}" +
                (x.Kind == 0 ? "" : x.Kind == 1 ? ",v:NULL" : $",v:{x.Number}") + "}")) + "]";
            bool range = random.Next(2) == 0;
            var starts = DocumentFrameBound.Bounds.Where(b => b.Category < 4 && (!range || b.Category is 0 or 2)).ToArray();
            var start = starts[random.Next(starts.Length)];
            var ends = DocumentFrameBound.Bounds.Where(b => b.Category > 0 && b.Category >= start.Category &&
                (!range || b.Category is 2 or 4)).ToArray();
            var end = ends[random.Next(ends.Length)];
            string frame = $"{(range ? "RANGE" : "ROWS")} BETWEEN {start.Text} AND {end.Text}";
            int nth = random.Next(1, 7), offset = random.Next(5);
            string direction = random.Next(2) == 0 ? "ASC" : "DESC";

            // Act. ROW_NUMBER identifies the engine's order within ties.
            var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT r.id AS id,ROW_NUMBER() OVER base AS pos," +
                "FIRST_VALUE(r.v) IGNORE NULLS OVER w AS a,LAST_VALUE(r.v) IGNORE NULLS OVER w AS b," +
                $"NTH_VALUE(r.v,{nth}) FROM FIRST IGNORE NULLS OVER w AS c,NTH_VALUE(r.v,{nth}) FROM LAST IGNORE NULLS OVER w AS d," +
                $"LAG(r.v,{offset},-99) IGNORE NULLS OVER base AS e,LEAD(r.v,{offset},-99) IGNORE NULLS OVER base AS f " +
                $"FROM {source} AS r WINDOW base AS (ORDER BY r.k {direction}),w AS (base {frame}) ORDER BY pos");

            // Assert. Scan the full partition for each output, applying the bounds and value predicate independently.
            rows.Count.ShouldBe(input.Length);
            var ordered = rows.Select(row => input[row.GetInt32(0)]).ToArray();
            for (int current = 0; current < ordered.Length; current++)
            {
                var member = ordered[current];
                int firstPeer = range ? Array.FindIndex(ordered, x => x.Key == member.Key) : current;
                int lastPeer = range ? Array.FindLastIndex(ordered, x => x.Key == member.Key) : current;
                var valued = ordered.Where((x, i) => start.Includes(i, firstPeer, true) &&
                    end.Includes(i, lastPeer, false) && x.Kind == 2).Select(x => (decimal?)x.Number).ToArray();
                decimal? here = member.Kind == 2 ? member.Number : null;
                decimal?[] expected =
                [
                    valued.FirstOrDefault(), valued.LastOrDefault(),
                    valued.ElementAtOrDefault(nth - 1), valued.Reverse().ElementAtOrDefault(nth - 1),
                    offset == 0 ? here : ordered.Take(current).Reverse().Where(x => x.Kind == 2)
                        .Select(x => x.Number).Skip(offset - 1).FirstOrDefault(-99),
                    offset == 0 ? here : ordered.Skip(current + 1).Where(x => x.Kind == 2)
                        .Select(x => x.Number).Skip(offset - 1).FirstOrDefault(-99)
                ];
                for (int column = 0; column < expected.Length; column++)
                {
                    var row = rows[current];
                    row.GetValue(column + 2).ShouldBe(expected[column], $"sample {sample}, {frame}, member {current}");
                    row.IsMissing(column + 2).ShouldBe(column >= 4 && offset == 0 && member.Kind == 0);
                }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IGNORE NULLS: each call evaluates its volatile argument once per input row")]
    [InlineData(32)]
    [InlineData(96)]
    public async Task Execute_VolatileArguments_ShouldVisitEachRowOnceAsync(int count)
    {
        // Arrange. The argument and the navigation default have separate observable effects.
        var evaluations = new int[count];
        int defaults = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("ignore-work");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("observe_row", x => { evaluations[(int)x]++; return x; }));
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("on_default", x => { defaults++; return -99m; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string arg = "CASE WHEN observe_row(x) % 10 = 0 THEN x END";
        string source = "[" + string.Join(",", Enumerable.Range(0, count)) + "]";
        var cases = new (string Call, string Frame, int Defaults)[]
        {
            ($"FIRST_VALUE({arg})", "ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING", 0),
            ($"LAST_VALUE({arg})", "", 0),
            ($"NTH_VALUE({arg},2) FROM LAST", "", 0),
            ($"LAG({arg},1,on_default(x))", "", 1),
            ($"LEAD({arg},1,on_default(x))", "", (count - 1) % 10 + 1)
        };
        foreach (var sample in cases)
        {
            Array.Clear(evaluations);
            defaults = 0;
            int visits = 0;
            database.SkipWindowCharge = charge =>
            {
                if (charge == DocumentWindowCharge.FrameVisit) { visits++; }
                return false;
            };
            try
            {
                // Act
                var rows = await DocumentSubqueryTests.RowsAsync(session,
                    $"SELECT {sample.Call} IGNORE NULLS OVER (ORDER BY x {sample.Frame}) AS v FROM {source} AS x");

                // Assert
                rows.Count.ShouldBe(count);
                visits.ShouldBe(count, sample.Call);
                evaluations.ShouldAllBe(n => n == 1);
                defaults.ShouldBe(sample.Defaults, sample.Call);
            }
            finally { database.SkipWindowCharge = null; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IGNORE NULLS: interrupted argument evaluation releases the partial partition index")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_InterruptedPartition_ShouldReleaseCachedValuesAsync(bool cancel)
    {
        // Arrange
        int calls = 0;
        using var cancellation = new CancellationTokenSource();
        var builder = DocumentDatabaseEngine.CreateBuilder("ignore-unwind");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, string>("payload", x =>
        {
            if (++calls == 3)
            {
                if (cancel) { cancellation.Cancel(); }
                else { throw new InvalidOperationException("probe"); }
            }
            return new string('x', 4096);
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var request = DocumentQueryRequest.FromOql("SELECT LAG(payload(x)) IGNORE NULLS OVER (ORDER BY x) AS v FROM [1,2,3,4] AS x");

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(cancellation.Token);
            async Task ExecuteAsync() => await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, cancellation.Token);
            if (cancel) { await Should.ThrowAsync<OperationCanceledException>(ExecuteAsync); }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(ExecuteAsync);
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05017");
            }
            memory.Bytes.ShouldBe(0L);
            return true;
        }, CancellationToken.None);
        calls.ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IGNORE NULLS: default budgets admit 30,000 sparse or all-NULL rows")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_ThirtyThousandSparseRows_ShouldReturnEveryValueAsync(bool allNull)
    {
        // Arrange
        // 30,000 rows exceed the old scan's 12,000-row failure point and leave room for unrelated charges under the default budget.
        const int count = 30_000, stride = 1_000;
        await using var engine = DocumentDatabaseEngine.Create("ignore-large", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        using var input = JsonDocument.Parse("[" + string.Join(",", Enumerable.Range(1, count)) + "]");
        var parameters = new Dictionary<string, object?> { ["rows"] = input.RootElement };
        string value = allNull ? "NULL" : "CASE WHEN x % 1000 = 1 THEN x END";
        string source = $"(SELECT x AS k,{value} AS y FROM @rows AS x) AS s";
        var cases = new (string Call, string Frame, Func<int, int> Expected)[]
        {
            ("LAST_VALUE(s.y)", "", k => k - (k - 1) % stride),
            ("LAG(s.y)", "", k => k == 1 ? 0 : k - 1 - (k - 2) % stride),
            ("LEAD(s.y)", "", k => k + stride - (k - 1) % stride),
            ("FIRST_VALUE(s.y)", " ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING", k => k + (stride - (k - 1) % stride) % stride),
            ("NTH_VALUE(s.y,2) FROM LAST", "", k => k - (k - 1) % stride - stride)
        };
        foreach (var sample in cases)
        {
            string sql = $"SELECT {sample.Call} IGNORE NULLS OVER (ORDER BY s.k{sample.Frame}) AS v FROM {source}";
            var actual = new List<int?>(count);
            bool missing = false;

            // Act
            var timer = Stopwatch.StartNew();
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                missing |= row.IsMissing(0);
                actual.Add(row.IsNull(0) ? null : row.GetInt32(0));
            }
            timer.Stop();

            // Assert
            _output.WriteLine($"OQ-W2 {count} {(allNull ? "all-NULL" : "sparse")} {sample.Call} {timer.ElapsedMilliseconds} ms");
            missing.ShouldBeFalse();
            var expected = Enumerable.Range(1, count).Select(sample.Expected)
                .Select(k => allNull || k < 1 || k > count ? null : (int?)k);
            actual.ShouldBe(expected, sample.Call);
        }
    }
}
