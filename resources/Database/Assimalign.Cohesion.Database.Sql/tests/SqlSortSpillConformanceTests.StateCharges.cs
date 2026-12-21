using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapPool;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapAcceptance;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    private const int additionalGroups = 100_000;
    private static readonly string[] _numbers = ["TINYINT", "SMALLINT", "INT", "BIGINT", "REAL", "DOUBLE PRECISION", "NUMERIC(12,2)"];
    private static readonly string[] _scalars = [.. _numbers, "BOOLEAN", "DATE", "TIME", "TIMESTAMP", "TIMESTAMPTZ",
        "INTERVAL", "UUID", "TEXT", "BINARY", "CHAR(160)", "JSON", "JSONB", "INT[]"];

    public static IEnumerable<object[]> GroupFunctions()
    {
        foreach (string function in new SqlFunctionCollection(null).OfType<SqlAggregateFunction>().Select(f => f.Name).Distinct())
        { yield return [function]; }
    }

    private static IEnumerable<(string Type, string Calls)> StateCalls(string function)
    {
        string[] types = function switch
        {
            "BOOL_AND" or "EVERY" or "BOOL_OR" => ["BOOLEAN"],
            "STRING_AGG" or "LISTAGG" => ["TEXT"],
            "SUM" or "AVG" or "STDDEV" or "STDDEV_SAMP" or "STDDEV_POP" or "VARIANCE" or "VAR_SAMP" or "VAR_POP" => ["NULL", .. _numbers],
            _ => ["NULL", .. _scalars],
        };
        foreach (string type in types)
        {
            if (type == "INT[]" && function == "ARRAY_AGG") { continue; }
            string argument = type switch
            {
                "INT[]" => "ARRAY[1,2]",
                "NULL" when function is "MIN" or "MAX" or "COUNT" or "SUM" or "AVG" => "NULL",
                "NULL" => "CAST(NULL AS INT)",
                _ => $"CAST(NULL AS {type})",
            };
            yield return (type, function switch
            {
                "STRING_AGG" => $"STRING_AGG({argument}, ',')",
                "LISTAGG" => $"LISTAGG({argument}) WITHIN GROUP (ORDER BY id)",
                "JSONB_OBJECT_AGG" => $"JSONB_OBJECT_AGG('k', {argument})",
                "JSON_OBJECTAGG" => $"JSON_OBJECTAGG('k' : {argument})",
                _ => $"{function}({argument})",
            });
        }
        switch (function)
        {
            case "COUNT":
                yield return ("NULL", "COUNT(*)");
                yield return ("INT", "COUNT(*),SUM(id) FILTER (WHERE id > 0)");
                yield return ("INT", "COUNT(id),MIN(id),MAX(id)");
                break;
            case "MIN":
                yield return ("INT", "MIN(id) FILTER (WHERE id > 0)");
                yield return ("INT", "MIN(DISTINCT id)");
                yield return ("INT", "MIN(id ORDER BY id)");
                yield return ("INT", "MIN(DISTINCT id ORDER BY id)");
                break;
            case "STDDEV":
                yield return ("NUMERIC(12,2)", "STDDEV(DISTINCT id)");
                yield return ("NUMERIC(12,2)", "STDDEV(DISTINCT id ORDER BY id)");
                break;
            case "ARRAY_AGG":
                yield return ("INT", "ARRAY_AGG(DISTINCT id)");
                break;
            case "LISTAGG":
                yield return ("TEXT", "LISTAGG('x', ',') WITHIN GROUP (ORDER BY id)");
                break;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Group state and its slot fit the aggregate charge over 100,000 groups (#1849)")]
    [MemberData(nameof(GroupFunctions))]
    public async Task GroupStateBytes_BuiltinFamilies_ShouldBoundRetainedStates(string function)
    {
        if (!SqlHeapProcess.IsChild)
        {
            await SqlHeapProcess.RunAsync(_output, GroupStateBytes_BuiltinFamilies_ShouldBoundRetainedStates, function);
            return;
        }

        await CheckStates(function, StateCalls(function));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Populated aggregate buffers fit the state and input charges (#1849)")]
    [InlineData("MIN(DISTINCT id)")]
    [InlineData("MIN(id ORDER BY id)")]
    [InlineData("MIN(DISTINCT id ORDER BY id)")]
    [InlineData("STDDEV(DISTINCT id)")]
    [InlineData("STDDEV(DISTINCT id ORDER BY id)")]
    [InlineData("ARRAY_AGG(DISTINCT id)")]
    [InlineData("LISTAGG(CAST(id AS TEXT), ',') WITHIN GROUP (ORDER BY id)")]
    [InlineData("STRING_AGG(CAST(id AS TEXT), ',')")]
    public async Task GroupStateBytes_PopulatedBuffers_ShouldFit(string calls)
    {
        if (!SqlHeapProcess.IsChild)
        {
            await SqlHeapProcess.RunAsync(_output, GroupStateBytes_PopulatedBuffers_ShouldFit, calls);
            return;
        }
        string type = calls.StartsWith("STRING_AGG", StringComparison.Ordinal) ? "TEXT" : "INT";
        await CheckStates("populated", [(type, calls)], populate: true);
    }

    private async Task CheckStates(string function, IEnumerable<(string Type, string Calls)> cases, bool populate = false)
    {
        // Arrange
        await using var engine = await Create("state-charge", 67108864);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE state_input(id INT)");
        using var pool = new HashPoolEvents();
        using var images = new WindowPoolLease();
        foreach (var (type, calls) in cases)
        {
            var plan = (SqlGroupPlan)new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql(
                $"SELECT id,{calls} FROM state_input GROUP BY id").Statement.SqlExpression);
            long charge = SqlPlanExecutor.GroupStateBytes(plan.Aggregates) - SqlPlanExecutor.GroupStateBytes([]);
            if (populate)
            {
                var aggregate = plan.Aggregates.Single();
                long expected = aggregate.IsBuffered ? 320L + 128L * aggregate.OrderBy.Count + 32L * aggregate.ArgumentCollations.Count : 128L;
                charge.ShouldBe(expected, calls);
            }
            var batch = new Batch(pool, _output, nameof(GroupStateBytes_BuiltinFamilies_ShouldBoundRetainedStates));
            var rounds = new List<Sample<(long Heap, long Extra)>>();

            // Act. Each row runs in an isolated process. Hold pooled arrays across
            // both full blocking collections, and retry a round affected by trimming.
            for (int round = 0; round < 3; round++)
            {
                rounds.Add(batch.Measure($"call={calls}|round={round}", readHeap =>
                {
                    images.Drain(pool);
                    return MeasureStates(plan.Aggregates, type, readHeap, populate);
                }));
            }

            // Assert. Round the marginal measurement to the nearest byte. A new
            // reference costs eight. Pin SUM's layout too, even with grant headroom.
            long limit = plan.Aggregates.Count == 1 && plan.Aggregates[0].Function is SqlSumFunction { IsFloating: false }
                ? Math.Min(56, charge) : charge;
            long Bytes() => (long)Math.Round(rounds.Min(x => x.Value.Heap - x.Value.Extra) / (double)additionalGroups);
            batch.Check(() => [Ceiling("state including slot", Bytes(), limit, Term.Maximum(rounds) / additionalGroups)], () =>
            {
                _output.WriteLine($"STATE_CHARGE|{function}|{type}|{calls}|{Bytes()}|{charge}|{rounds[0].Value.Heap / (double)additionalGroups}|{rounds[0].Value.Extra / (double)additionalGroups}");
                Bytes().ShouldBeLessThanOrEqualTo(limit, calls);
            });
            await batch.CompleteAsync();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Heap, long Extra) MeasureStates(IReadOnlyList<SqlGroupAggregate> aggregates, string type, Func<long> readHeap, bool populate)
    {
        const int warmup = 1024;
        // The literal array is one shared input. Each group keeps only a reference.
        var array = type == "INT[]" ? SqlArray.FromParameter(new int[] { 1, 2 }) : null;
        var metrics = new SqlStatementMetrics();
        using var work = new SqlJsonPathExecution(metrics, long.MaxValue);
        work.Enter();
        // The fixed group charge covers the array header. Replace empty arrays
        // with live ones so the delta includes the actual slots without assuming
        // their size. The ledger separately pays for retained values and builders.
        var roots = new SqlPlanExecutor.GroupAggregateSlot[additionalGroups + warmup][];
        for (int i = warmup; i < roots.Length; i++) { roots[i] = new SqlPlanExecutor.GroupAggregateSlot[0]; }
        var collations = new Collation[aggregates.Count];
        Array.Fill(collations, Collation.Binary);
        SqlSelectMemory[]? memory = populate ? new SqlSelectMemory[3 * aggregates.Count] : null;
        var evaluator = new SqlExpressionEvaluator([], null);
        long reserved = 0;
        Fill(0, warmup);
        long small = readHeap(), initial = metrics.HashMemoryBytes;
        Fill(warmup, warmup + additionalGroups);
        long bytes = readHeap() - small;
        GC.KeepAlive(roots);
        GC.KeepAlive(memory);
        long extra = metrics.HashMemoryBytes - initial;
        metrics.ReleasePlainSelectMemory(reserved);
        return (bytes, extra);

        void Fill(int first, int last)
        {
            SqlValueBuffer buffer = default;
            for (int i = first; i < last; i++)
            {
                var states = SqlPlanExecutor.CreateGroupStates(aggregates, collations, null, CancellationToken.None, default);
                roots[i] = states;
                for (int j = 0; j < states.Length; j++)
                {
                    var aggregate = aggregates[j];
                    var accumulator = states[j].Accumulator;
                    var values = buffer[..aggregate.Arguments.Length];
                    if (populate && states[j].Buffer is { } state)
                    {
                        // Feed one real tuple through admission. While consuming an ordered
                        // group, the input list and its accumulator can both still be live.
                        AddBufferedInput(null!, state, aggregate, collations[j], evaluator, [i], CancellationToken.None,
                            default, null, false, ref reserved, metrics, long.MaxValue, memory, j, null);
                        if (state.Inputs is null) { continue; }
                        for (int k = 0; k < values.Length; k++) { values[k] = SqlValue.FromObject(state.Inputs[0][k]); }
                    }
                    else
                    {
                        var value = SqlValue.FromObject(array ?? StateValue(type, i));
                        if (values.Length != 0) { values[0] = value; }
                        if (aggregate.Function is SqlJsonAggregateFunction && values.Length == 2)
                        { values[0] = SqlValue.FromString("k"); values[1] = value; }
                        if (aggregate.Function is SqlStringAggregateFunction && values.Length == 2)
                        { values[1] = SqlValue.FromString(","); }
                    }
                    int rows = populate && !aggregate.IsBuffered ? 2 : 1;
                    for (int row = 0; row < rows; row++)
                    {
                        SqlPlanExecutor.AdmitNativeAggregateState(accumulator, values, ref reserved, metrics, long.MaxValue,
                            ref memory, aggregates, j);
                        accumulator.AddResolved(new SqlArguments(values));
                    }
                }
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AddAggregateInput")]
    private static extern long AddBufferedInput(SqlPlanExecutor executor, SqlPlanExecutor.GroupAggregateState state,
        SqlGroupAggregate aggregate, Collation collation, SqlExpressionEvaluator evaluator, object?[] source,
        CancellationToken token, DateTimeOffset timestamp, SqlWindowMemory? window, bool retainDistinct, ref long reserved,
        SqlStatementMetrics metrics, long budget, SqlSelectMemory[]? memory, int index, Func<string, SqlStatementMetrics, bool>? skip);

    private static object? StateValue(string type, int i) => type switch
    {
        "NULL" => null, "TINYINT" => (sbyte)(i % 100), "SMALLINT" => (short)i, "INT" => i, "BIGINT" => (long)i,
        "REAL" => (float)i, "DOUBLE PRECISION" => (double)i, "NUMERIC(12,2)" => (decimal)i,
        "BOOLEAN" => i % 2 == 0, "DATE" => new DateOnly(2026, 1, 1).AddDays(i), "TIME" => new TimeOnly(i),
        "TIMESTAMP" => new DateTime(2026, 1, 1).AddTicks(i), "TIMESTAMPTZ" => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(i),
        "INTERVAL" => TimeSpan.FromTicks(i), "UUID" => new Guid(i, 0, 0, new byte[8]),
        "TEXT" => new string('x', 32), "BINARY" => new byte[32], "CHAR(160)" => new SqlCharacter(new string('x', 159) + " "),
        "JSON" => new string('1', 8), "JSONB" => SqlJsonbValue.FromCanonical("1234"u8.ToArray()),
        "BYTE" => (byte)i, "USHORT" => (ushort)i, "UINT" => (uint)i, "ULONG" => (ulong)i, "CLRCHAR" => (char)i,
        _ => throw new InvalidOperationException()
    };
}
