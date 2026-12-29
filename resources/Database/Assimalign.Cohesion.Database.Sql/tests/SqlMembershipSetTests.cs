using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlMembershipSetTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Fixed and query lists agree with scalar OR and AND")]
    [InlineData("INT", "1", "2", "3")]
    [InlineData("NUMERIC", "1.00", "2.25", "3.5")]
    [InlineData("REAL", "1", "2", "3")]
    [InlineData("DOUBLE PRECISION", "1", "2", "3")]
    [InlineData("TEXT", "a", "b", "c")]
    [InlineData("CHAR(6)", "a ", "b   ", "c")]
    [InlineData("BOOLEAN", "false", "true", "true")]
    [InlineData("DATE", "2026-01-01", "2026-01-02", "2026-01-03")]
    [InlineData("TIME", "01:00:00", "02:00:00", "03:00:00")]
    [InlineData("TIMESTAMP", "2026-01-01 01:00:00", "2026-01-01 02:00:00", "2026-01-01 03:00:00")]
    [InlineData("TIMESTAMPTZ", "2026-01-01 01:00:00+00:00", "2026-01-01 02:00:00+00:00", "2026-01-01 03:00:00+00:00")]
    [InlineData("INTERVAL", "1 hour", "2 hours", "3 hours")]
    [InlineData("UUID", "00000000-0000-0000-0000-000000000001",
        "00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003")]
    [InlineData("BYTEA", "abcdefgh1", "abcdefgh2", "abcdefgh3")]
    [InlineData("JSONB", "1", "2", "3")]
    [InlineData("INT[]", "{1,NULL}", "{2,NULL}", "{3,NULL}")]
    [InlineData("mood", "cold", "warm", "hot")]
    public async Task ExecuteAsync_AllComparisons_ShouldMatchScalarLogic(string type, string low, string high, string miss)
    {
        await using var engine = SqlDatabaseEngine.Create("membership", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        if (type == "mood") { await session.ExecuteAsync("CREATE TYPE mood AS ENUM ('cold','warm','hot')"); }
        string Cast(string value) => $"CAST('{value}' AS {type})";
        string a = Cast(low), b = Cast(high);
        await session.ExecuteAsync($"CREATE TABLE probes(v {type})");
        await session.ExecuteAsync($"INSERT INTO probes VALUES ({a}),({b}),({Cast(miss)}),(NULL),({a}),({b})");
        await session.ExecuteAsync($"CREATE TABLE choices(c {type})");
        await session.ExecuteAsync($"INSERT INTO choices VALUES ({a}),({b}),({a}),({b}),({a}),({b}),({a}),({b}),({a}),({b})");
        foreach (bool unknown in new[] { false, true })
        {
            if (unknown) { await session.ExecuteAsync("INSERT INTO choices VALUES (NULL)"); }
            string List(string first, string second) =>
                string.Join(",", Enumerable.Repeat(first, 9)) + (unknown ? ",NULL," : ",") + second;
            string list = List(a, b);
            string inputs = List(low, high);
            var parameters = new Dictionary<string, object?> { ["x"] = low, ["y"] = high, ["items"] = "{" + inputs + "}" };
            var terms = new List<string>();
            var checks = new List<(int Expected, int Actual)>();
            void Compare(string expected, params string[] forms)
            {
                int index = terms.Count;
                terms.Add(expected);
                foreach (string form in forms) { checks.Add((index, terms.Count)); terms.Add(form); }
            }
            foreach (string op in new[] { "=", "<>", "<", "<=", ">", ">=" })
            {
                foreach (string quantifier in new[] { "ANY", "ALL" })
                {
                    string combine = quantifier == "ALL" ? " AND " : " OR ";
                    string expected = $"v {op} {a}" + combine + $"v {op} {b}" +
                        (unknown ? combine + $"v {op} NULL" : "");
                    string prefix = $"v {op} {quantifier}";
                    var forms = new List<string> { $"{prefix} (SELECT c FROM choices)" };
                    if (type is not ("mood" or "INT[]"))
                    {
                        forms.Add($"{prefix} (ARRAY[{list}])");
                        forms.Add($"{prefix} (CAST('{{{inputs}}}' AS {type}[]))");
                        forms.Add($"{prefix} (CAST(@items AS {type}[]))");
                    }
                    if (op == "=" && quantifier == "ANY" || op == "<>" && quantifier == "ALL")
                    {
                        string test = op == "=" ? "v IN" : "v NOT IN";
                        forms.Add($"{test} (SELECT c FROM choices)");
                        forms.Add($"{test} ({list})");
                        if (type != "mood")
                        { forms.Add($"{test} ({List($"CAST(@x AS {type})", $"CAST(@y AS {type})")})"); }
                    }
                    Compare(expected, forms.ToArray());
                }
            }
            var rows = await RowsAsync(session, "SELECT " + string.Join(",", terms) + " FROM probes", parameters);
            rows.Count.ShouldBe(6);
            foreach (var row in rows)
            {
                foreach (var (expected, actual) in checks) { row[actual].ShouldBe(row[expected], terms[actual]); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Both hash and comparison honor the selected collation")]
    [InlineData("binary", false)]
    [InlineData("case_insensitive", false)]
    [InlineData("case_accent_insensitive", true)]
    public async Task ExecuteAsync_TextIdentity_ShouldIncludeCollation(string collation, bool accent)
    {
        await using var engine = SqlDatabaseEngine.Create("collation", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE probes(v TEXT)");
        // The decomposed accent makes a different length equal only under the accent-insensitive collation.
        await session.ExecuteAsync("INSERT INTO probes VALUES ('other'),('cafe'),('CAFÉ'),('café'),('cafe\u0301'),(NULL)");
        string list = "'x','y','x','x','y','x','x','x','x','café'";
        string v = "v COLLATE " + collation;
        var rows = await RowsAsync(session, $"""
            SELECT {v} IN ({list}), {v} = ANY(ARRAY[{list}]),
                {v} IN (SELECT CASE WHEN g.n=10 THEN 'café' ELSE 'x' END FROM generate_series(1,10) g(n)),
                {v} = 'x' OR {v} = 'y' OR {v} = 'café'
            FROM probes
            """);
        foreach (var row in rows) { row.Take(3).ShouldBe(Enumerable.Repeat(row[3], 3)); }
        rows.Count(r => r[0] is true).ShouldBe(accent ? 4 : collation == "binary" ? 1 : 2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array quantifiers promote exact inputs and put NaN last")]
    public async Task ExecuteAsync_ArrayOrdering_ShouldFollowItsOperator()
    {
        await using var engine = SqlDatabaseEngine.Create("ordering", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        string list = "1,1,1,1,1,1,1,1,1,9007199254740993";
        var rows = await RowsAsync(session, $$"""
            SELECT CAST('9007199254740992' AS DOUBLE PRECISION) = ANY(ARRAY[{{list}}]),
                CAST('9007199254740992' AS DOUBLE PRECISION) IN ({{list}}),
                CAST('NaN' AS DOUBLE PRECISION) > ALL(ARRAY[{{list}}]),
                5 < ANY(CAST('{1,1,1,1,1,1,1,1,1,NaN}' AS DOUBLE PRECISION[])),
                CAST('NaN' AS DOUBLE PRECISION) < ALL(SELECT n FROM generate_series(1,10) g(n)),
                NULL = ANY(CAST(ARRAY[] AS INT[])), NULL <> ALL(SELECT 1 WHERE FALSE),
                1 IN (NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)
            FROM generate_series(1,4) g(n)
            """);
        foreach (var row in rows) { row.ShouldBe(new object?[] { true, false, true, true, true, false, true, null }); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Large values and cross-type equalities find a non-first candidate")]
    public async Task ExecuteAsync_MixedIdentities_ShouldFindEqualValues()
    {
        await using var engine = SqlDatabaseEngine.Create("large", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE choices(v TEXT)");
        await session.ExecuteAsync("INSERT INTO choices SELECT RPAD(CAST(n AS TEXT),100000,'x') FROM generate_series(1,12) g(n)");
        var rows = await RowsAsync(session, """
            SELECT RPAD('12',100000,'x') IN (SELECT v FROM choices),
                CAST('b' AS CHAR(4)) IN ('a','a','a','a','a','a','a','a','a',CAST('b   ' AS TEXT)),
                DATE '2025-01-01' IN (SELECT TIMESTAMP '2025-01-01 00:00:00' FROM choices),
                TIMESTAMP '2025-01-01 00:00:00' IN (NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,
                    DATE '2024-01-01',CAST('2025-01-01 01:00:00+01:00' AS TIMESTAMPTZ)),
                CAST('{"a":1}' AS JSONB) IN (NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,
                    CAST('2' AS JSONB), CAST('{"a":1.00}' AS JSONB))
            FROM generate_series(1,3) g(n)
            """);
        foreach (var row in rows) { row.ShouldBe(new object?[] { true, true, true, true, true }); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Long lists probe the first value and one matching hash")]
    public async Task ExecuteAsync_LongLists_ShouldBoundComparisons()
    {
        await using var engine = SqlDatabaseEngine.Create("count", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE probes(v INT)");
        await session.ExecuteAsync("INSERT INTO probes SELECT 1000 FROM generate_series(1,100) g(n)");
        string list = string.Join(",", Enumerable.Range(1, 1000));
        foreach (string term in new[] { "IN (SELECT n FROM generate_series(1,1000) g(n))", $"IN ({list})",
            $"= ANY (ARRAY[{list}])", $"= ANY (CAST('{{{list}}}' AS INT[]))", "= ANY (@a)" })
        {
            int comparisons = 0;
            SqlRowCollector.ObserveBuffer = (phase, _) => { if (phase == "membership-compare") { comparisons++; } };
            try
            {
                var rows = await RowsAsync(session, $"SELECT v {term} FROM probes",
                    new Dictionary<string, object?> { ["a"] = Enumerable.Range(1, 1000).ToArray() });
                rows.Count(r => r[0] is true).ShouldBe(100);
                comparisons.ShouldBeInRange(198, 201, term);
            }
            finally { SqlRowCollector.ObserveBuffer = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Shared CHECK lists stay intact across concurrent writers")]
    public async Task ExecuteAsync_SharedCheck_ShouldPublishOnce()
    {
        await using var engine = SqlDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        string list = string.Join(",", Enumerable.Range(1, 256));
        await session.ExecuteAsync($"CREATE TABLE checked_rows(v INT CHECK (v IN ({list})))");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(0, 6).Select(async i =>
        {
            await using var writer = await database.CreateSessionAsync();
            await start.Task;
            for (int j = 0; j < 12; j++)
            { await writer.ExecuteAsync($"INSERT INTO checked_rows VALUES (256),({i + 2}),(1)"); }
            await Should.ThrowAsync<DatabaseException>(async () => await writer.ExecuteAsync("INSERT INTO checked_rows VALUES (257)"));
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(writers);
        (await RowsAsync(session, "SELECT COUNT(*) FROM checked_rows")).Single()[0].ShouldBe(216L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An optional membership reservation can fail or be reclaimed")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_WindowAndStatement_ShouldReturnSetReservation(bool window, bool refuse)
    {
        // The lookup of 1,000 values is larger than a sixteenth of the budget.
        const int budget = 262144;
        await using var engine = SqlDatabaseEngine.Create("budget", new() { StatementMemoryBudget = budget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE p(v INT)");
        await session.ExecuteAsync("INSERT INTO p VALUES (1),(257),(258)");
        string term = "v IN (SELECT n FROM generate_series(2,1001) g(n))";
        string sql = window ? $"SELECT COUNT(*) FILTER (WHERE {term}) OVER () FROM p" :
            $"SELECT COUNT(*) FROM p WHERE {term}";
        int reservations = 0;
        SqlStatementMetrics.AfterMemoryReservation = (_, bytes) =>
        {
            if (bytes != SqlMembershipSet.Bytes(2048)) { return; }
            reservations++;
            if (refuse) { throw SqlExecutionException.StatementMemoryBudget(budget); }
        };
        try
        {
            var rows = await RowsAsync(session, sql);
            rows.Count.ShouldBe(window ? 3 : 1);
            rows[0][0].ShouldBe(2L);
            reservations.ShouldBe(1);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A refused set can spill or keep its vector on quota exhaustion")]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 8388608)]
    [InlineData(true, 8388608)]
    public async Task ExecuteAsync_RefusedSet_ShouldKeepAdmittedInput(bool window, long quota)
    {
        const int budget = 262144;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("budget");
            builder.Options.TempDirectory = directory.FullName;
            builder.Options.StatementMemoryBudget = budget;
            builder.Options.StatementTempSpaceQuota = quota;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE p(v INT)");
            await session.ExecuteAsync("INSERT INTO p VALUES (1),(257),(258)");
            bool refused = false, sealedRun = false;
            SqlStatementMetrics.AfterMemoryReservation = (_, bytes) =>
            {
                if (refused || bytes != SqlMembershipSet.Bytes(2048)) { return; }
                refused = true;
                throw SqlExecutionException.StatementMemoryBudget(budget);
            };
            SqlRowCollector.ObserveSpill = phase => sealedRun |= phase == "membership-sealed";
            const string term = "v IN (SELECT n FROM generate_series(2,1001) g(n))";
            string sql = window ? $"SELECT COUNT(*) FILTER (WHERE {term}) OVER () FROM p" :
                $"SELECT COUNT(*) FROM p WHERE {term}";
            var rows = await RowsAsync(session, sql);
            rows.Count.ShouldBe(window ? 3 : 1);
            rows[0][0].ShouldBe(2L);
            refused.ShouldBeTrue();
            sealedRun.ShouldBe(quota > 1);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
        finally
        {
            SqlStatementMetrics.AfterMemoryReservation = null;
            SqlRowCollector.ObserveSpill = null;
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A nested reader sees its owner's set until another operator needs the grant")]
    public void ReserveHashMemory_LaterPressure_ShouldKeepVectorAndReclaimSet()
    {
        const int budget = 4096;
        var metrics = new SqlStatementMetrics();
        var owner = SqlSubqueryValues.WithMemory(null, 0, [], false, metrics, budget);
        var nested = new SqlSubqueryValues(owner);
        object?[] values = Enumerable.Range(1, 50).Cast<object?>().ToArray();
        owner.Admit(values, false);
        owner.StatementValues.Add(1, values);
        long vector = metrics.HashMemoryBytes;
        var set = SqlMembershipSet.Create(values, Collation.Binary, 128, optional: true, CancellationToken.None);
        metrics.FitsLookupAllowance(set.ReservedBytes, budget).ShouldBeFalse();
        metrics.ReservePlainSelectMemory(set.ReservedBytes, budget);
        owner.StatementValues.RegisterMembership(values, set, metrics);
        nested.StatementValues.Membership(values).ShouldBeSameAs(set);
        metrics.AvailableWithMembership(budget).ShouldBe(budget - vector);
        metrics.ReserveHashMemory(budget - vector, budget);
        nested.StatementValues.Membership(values).ShouldBeNull();
        nested.StatementValues[1].ShouldBeSameAs(values);
        metrics.ReleaseHashMemory(budget - vector);
        nested.ReleaseMemory();
        metrics.HashMemoryBytes.ShouldBe(vector);
        owner.ReleaseMemory();
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Lookups that fit a sixteenth of the budget together stay beside it")]
    public void ReserveHashMemory_LookupsWithinAllowance_ShouldStay()
    {
        // Arrange: room for one lookup of 128 slots (1,280 bytes) and one of 16 (384 bytes).
        const int budget = 16 * 1700;
        var metrics = new SqlStatementMetrics();
        var frame = SqlSubqueryValues.WithMemory(null, 0, [], false, metrics, budget);
        object?[] first = Enumerable.Range(1, 80).Cast<object?>().ToArray();
        object?[] second = Enumerable.Range(1, 8).Cast<object?>().ToArray();
        frame.Admit(first, false);
        frame.Admit(second, false);
        frame.StatementValues.Add(1, first);
        frame.StatementValues.Add(2, second);
        long vectors = metrics.HashMemoryBytes;
        var kept = SqlMembershipSet.Create(first, Collation.Binary, 128, optional: false, CancellationToken.None);
        var small = SqlMembershipSet.Create(second, Collation.Binary, 16, optional: false, CancellationToken.None);

        // Act
        metrics.FitsLookupAllowance(kept.ReservedBytes, budget).ShouldBeTrue();
        frame.StatementValues.RegisterMembership(first, kept, metrics);
        bool twice = metrics.FitsLookupAllowance(kept.ReservedBytes, budget);
        bool remaining = metrics.FitsLookupAllowance(small.ReservedBytes, budget);
        frame.StatementValues.RegisterMembership(second, small, metrics);
        long counted = metrics.HashMemoryBytes;
        metrics.ReserveHashMemory(budget - vectors, budget);

        // Assert
        twice.ShouldBeFalse();
        remaining.ShouldBeTrue();
        counted.ShouldBe(vectors);
        frame.StatementValues.Membership(first).ShouldBeSameAs(kept);
        frame.StatementValues.Membership(second).ShouldBeSameAs(small);
        metrics.ReleaseHashMemory(budget - vectors);
        frame.ReleaseMemory();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.FitsLookupAllowance(kept.ReservedBytes, budget).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A lookup keeps answering each row beside rows that go to a file")]
    [InlineData("SELECT v,pad FROM p WHERE v NOT IN (SELECT n FROM generate_series(1,257) g(n)) ORDER BY pad,v")]
    [InlineData("SELECT DISTINCT v,pad FROM p WHERE v NOT IN (SELECT n FROM generate_series(1,257) g(n))")]
    [InlineData("SELECT v,pad,COUNT(*) FROM p WHERE v NOT IN (SELECT n FROM generate_series(1,257) g(n)) GROUP BY v,pad")]
    [InlineData("SELECT v,pad FROM p JOIN generate_series(1,1) q(k) ON k<=v WHERE v NOT IN (SELECT n FROM generate_series(1,257) g(n))")]
    [InlineData("SELECT v,pad,COUNT(*) OVER (PARTITION BY v) FROM p WHERE v NOT IN (SELECT n FROM generate_series(1,257) g(n))")]
    public async Task ExecuteAsync_ListBesideSpill_ShouldAskTheLookupForEachRow(string sql)
    {
        // Arrange: 4,000 rows of about 200 bytes need four times the statement's memory.
        const int rows = 4000;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("beside");
            builder.Options.TempDirectory = directory.FullName;
            builder.Options.StatementMemoryBudget = 262144;
            builder.Options.StatementTempSpaceQuota = 67108864;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE p(v INT,pad VARCHAR(200))");
            await session.ExecuteAsync($"INSERT INTO p SELECT n,RPAD(CAST(n * 7919 % {rows} AS VARCHAR(8)),200,'x') FROM generate_series(1,{rows}) g(n)");
            int probes = 0, spills = 0;
            SqlRowCollector.ObserveBuffer = (name, value) =>
            { if (name == "membership-compare" && Equals(value, 1)) { probes++; } };
            SqlRowCollector.ObserveSpill = _ => spills++;

            // Act
            var result = await RowsAsync(session, sql);

            // Assert: a row first meets the list's first value, 1, and nothing walks the list.
            result.Count.ShouldBe(rows - 257);
            spills.ShouldBeGreaterThan(0);
            probes.ShouldBeGreaterThanOrEqualTo(rows);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        }
        finally
        {
            SqlRowCollector.ObserveBuffer = null;
            SqlRowCollector.ObserveSpill = null;
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Parameterized lists rebind on cache hits and preserve index ranges")]
    public async Task ExecuteAsync_ChangedParameter_ShouldNotReuseHash()
    {
        await using var engine = SqlDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE p(v INT PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO p SELECT n FROM generate_series(1,500) g(n)");
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        try
        {
            foreach (int value in new[] { 11, 27, 43 })
            {
                var rows = await RowsAsync(session, "SELECT v FROM p WHERE v IN (1,2,3,4,5,6,7,8,9,@v)",
                    new Dictionary<string, object?> { ["v"] = value });
                rows.Select(r => (int)r[0]!).Order().ShouldBe([1, 2, 3, 4, 5, 6, 7, 8, 9, value]);
            }
            hits.ShouldBe([false, true, true]);
        }
        finally { database.PlanCache.Planned = null; }
        foreach (int value in new[] { 33, 17, 99 })
        {
            var rows = await RowsAsync(session, """
                SELECT v FROM p WHERE v IN (1,2,3,4,5,6,7,8,9,CAST(@v AS INT))
                    AND v = ANY(ARRAY[10,11,12,13,14,15,16,18,19,CAST(@v AS INT)])
                    AND v = ANY(CAST(@items AS INT[]))
                """, new Dictionary<string, object?> { ["v"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["items"] = "{10,11,12,13,14,15,16,18,19," + value + "}" });
            rows.Single()[0].ShouldBe(value);
        }
        foreach (string filter in new[]
        {
            "v IN (CAST('7' AS INT),CAST('18' AS INT))",
            "v = ANY(ARRAY[7,18])", "v = ANY(CAST('{7,18}' AS INT[]))",
        })
        {
            var rows = await RowsAsync(session, "SELECT v FROM p WHERE " + filter);
            rows.Select(r => (int)r[0]!).Order().ShouldBe([7, 18]);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(2, filter);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CAST and ARRAY keep type, parameter origin and failure location")]
    public void Bind_FixedExpressions_ShouldKeepProvenanceAndDeferErrors()
    {
        var parameters = new Dictionary<string, object?> { ["v"] = "7" };
        var scope = new SqlExpressionEvaluator([], parameters);
        var deferred = new SqlExpressionEvaluator([], parameters, foldConstants: false);
        foreach (string sql in new[] { "CAST(@v AS INT)", "ARRAY[CAST(@v AS INT),8]", "CAST(ARRAY[1,@v] AS INT[])" })
        {
            var syntax = Expression(sql);
            scope.Bind(syntax).ShouldBeOfType<SqlBoundParameterConstant>();
            deferred.Bind(syntax).ShouldNotBeAssignableTo<SqlBoundConstant>();
        }
        scope.Bind(Expression("CAST('7' AS INT)")).ShouldBeAssignableTo<SqlBoundConstant>().Value.ShouldBe(7);
        scope.Bind(Expression("ARRAY[1,2]")).ShouldBeAssignableTo<SqlBoundConstant>().Value.ShouldBeOfType<SqlArray>();
        foreach (string sql in new[] { "CAST('bad' AS INT)", "ARRAY[1, CAST('bad' AS INT)]", "CAST(ARRAY['bad'] AS INT[])" })
        {
            var syntax = Expression(sql);
            var bound = scope.Bind(syntax);
            var original = deferred.Bind(syntax);
            var failure = Should.Throw<DatabaseException>(() => scope.Evaluate(bound, []));
            var expected = Should.Throw<DatabaseException>(() => deferred.Evaluate(original, []));
            failure.Diagnostics[0].Code.ShouldBe(expected.Diagnostics[0].Code);
            failure.Diagnostics[0].Start.ShouldBe(expected.Diagnostics[0].Start);
            failure.Message.ShouldBe(expected.Message);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Empty inputs and skipped branches do not reach bad CAST or ARRAY")]
    public async Task ExecuteAsync_LazyExpressions_ShouldKeepReturningAndViewTypes()
    {
        await using var engine = SqlDatabaseEngine.Create("fold", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE p(v INT CHECK(v = ANY(ARRAY[CAST('1' AS INT),2,3,4,5,6,7,8,9,10])))");
        await session.ExecuteAsync("CREATE VIEW typed AS SELECT CAST('07' AS INT) AS a, ARRAY[1,2] AS b FROM p");
        (await RowsAsync(session, "SELECT VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='typed'"))
            .Single()[0].ShouldBe("SELECT CAST('07' AS INT) AS a, ARRAY[1, 2] AS b FROM p");
        (await RowsAsync(session, "SELECT CHECK_CLAUSE FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS"))
            .Single()[0].ShouldBe("v = ANY (ARRAY[CAST('1' AS INT), 2, 3, 4, 5, 6, 7, 8, 9, 10])");
        (await RowsAsync(session, "SELECT CAST('bad' AS INT), CAST(ARRAY['oops'] AS INT[]) FROM p")).ShouldBeEmpty();
        var rows = await RowsAsync(session, "INSERT INTO p VALUES(1) RETURNING CAST('7' AS INT), (ARRAY[1,2])[2]");
        rows.Single().ShouldBe(new object?[] { 7, 2 });
        (await RowsAsync(session, "SELECT a,b[2] FROM typed")).Single().ShouldBe(new object?[] { 7, 2 });
        (await RowsAsync(session, """
            SELECT CASE WHEN v=1 THEN CAST('7' AS INT) ELSE CAST('bad' AS INT) END,
                (COALESCE(ARRAY[2],CAST(ARRAY['bad'] AS INT[])))[1] FROM p
            """)).Single().ShouldBe(new object?[] { 7, 2 });
        await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, "SELECT CAST(ARRAY['oops'] AS INT[]) FROM p"));
        const string predicate = "v = ANY (ARRAY[1, CAST('2' AS INT)])";
        await session.ExecuteAsync("CREATE INDEX ix ON p(v) WHERE " + predicate);
        (await RowsAsync(session, "SELECT PREDICATE FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME='ix'"))
            .Single()[0].ShouldBe(predicate);
        var plan = await RowsAsync(session, "EXPLAIN SELECT v FROM p WHERE " + predicate);
        plan.Any(row => row[5] is string detail &&
            detail.Contains("implied_by=" + predicate, StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Typed casts preserve literal checks and common-type errors")]
    public async Task ExecuteAsync_TypedConstants_ShouldKeepAnalysisAndRuntimeErrorsSeparate()
    {
        await using var engine = SqlDatabaseEngine.Create("typed", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE p(v INT)");
        const string like = "SELECT 'a' LIKE 'a' ESCAPE CAST('xx' AS TEXT) FROM p";
        const string call = "SELECT 'a' LIKE 'a' ESCAPE LOWER(CAST('XX' AS TEXT)) FROM p";
        const string trunc = "SELECT DATE_TRUNC(CAST('bad' AS TEXT), TIMESTAMP '2026-01-01 01:00:00') FROM p";
        (await RowsAsync(session, like)).ShouldBeEmpty();
        (await RowsAsync(session, call)).ShouldBeEmpty();
        (await RowsAsync(session, trunc)).ShouldBeEmpty();
        await session.ExecuteAsync("INSERT INTO p VALUES (1)");
        foreach (var (sql, code) in new[]
        {
            (like, "CS02034"),
            (call, "CS02034"),
            ("SELECT TO_TSVECTOR(CAST('simple' AS TEXT),'a')", "CS05102"),
            ("SELECT CASE WHEN FALSE THEN CAST('5' AS TEXT) ELSE 1 END", "CS02080"),
            ("SELECT COALESCE(CAST('1' AS TEXT),2)", "CS02080"),
            ("SELECT CAST('1' AS TEXT) UNION SELECT 2", "CS02003"),
        })
        {
            var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));
            failure.Diagnostics[0].Code.ShouldBe(code, sql);
        }
        await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, trunc));
        (await RowsAsync(session, "SELECT CAST(ARRAY[1] AS INT[]) UNION SELECT ARRAY[1]")).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Application casts and domain checks run for every reached row")]
    public async Task ExecuteAsync_ApplicationConversions_ShouldStayPerRow()
    {
        int casts = 0, checks = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("conversions");
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            value => { casts++; return value ? 1 : 0; }, SqlCastContext.Explicit));
        builder.Types.Add(SqlType.CreateDomain("positive", SqlType.Integer, SqlScalarFunction.Create("positive_check",
            (int value) => { checks++; return value > 0; }, SqlFunctionVolatility.Immutable)));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var rows = await RowsAsync(session, "SELECT CAST(TRUE AS INT), CAST(1 AS positive) FROM generate_series(1,5) g(n)");
        rows.Count.ShouldBe(5);
        casts.ShouldBe(5);
        checks.ShouldBe(5);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Short circuit and cancellation apply to both lookup paths")]
    public void Evaluate_MixedOrCanceledLists_ShouldKeepInputOrder()
    {
        var scope = new SqlExpressionEvaluator([], null);
        var mixed = scope.Bind(Expression("1 IN (1,'bad',2,3,4,5,6,7,8,9)"));
        var failed = scope.Bind(Expression("0 IN (1,'bad',2,3,4,5,6,7,8,9)"));
        var computed = scope.Bind(Expression("1 IN (1,CAST('bad' AS INT),2,3,4,5,6,7,8,9)"));
        for (int i = 0; i < 3; i++)
        {
            scope.Evaluate(mixed, []).ShouldBe(true);
            scope.Evaluate(computed, []).ShouldBe(true);
            var error = Should.Throw<DatabaseException>(() => scope.Evaluate(failed, []));
            error.Diagnostics[0].Code.ShouldBe("CS02055");
        }

        var list = scope.Bind(Expression("20 IN (1,2,3,4,5,6,7,8,9,10)")).ShouldBeOfType<SqlBoundIn>();
        var canceled = new CancellationToken(true);
        var other = new SqlExpressionEvaluator([], null, cancellationToken: canceled);
        Should.Throw<OperationCanceledException>(() => other.Evaluate(list, []));
        Should.Throw<OperationCanceledException>(() => list.Lookup(canceled));
        scope.Evaluate(list, []).ShouldBe(false);
        Should.Throw<OperationCanceledException>(() => other.Evaluate(list, []));

        var array = scope.Bind(Expression("20 = ANY(ARRAY[1,2,3,4,5,6,7,8,9,10])"));
        scope.Evaluate(array, []).ShouldBe(false);
        scope.Evaluate(array, []).ShouldBe(false);
        using var work = new SqlJsonPathExecution(cancellationToken: canceled);
        work.Enter();
        Should.Throw<OperationCanceledException>(() => scope.Evaluate(array, []))
            .CancellationToken.ShouldBe(canceled);
    }

    private static SqlExpression Expression(string sql)
        => ((SqlSelectExpression)((SqlQueryStatement)new SqlQueryParser().Parse("SELECT " + sql)).SqlExpression!).Columns[0].Expression;

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var rows = new List<object?[]>();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return rows;
    }
}
