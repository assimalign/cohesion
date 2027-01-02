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
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlStoredReadTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Full reads agree with row decoding on mixed versions and layouts")]
    [InlineData(775091, false)]
    [InlineData(320459, true)]
    public async Task ExecuteAsync_RandomFullReads_ShouldMatchDecodedInput(int seed, bool clustered)
    {
        // Arrange. Keep old, missing, explicitly NULL and newly written tails in one table.
        var random = new Random(seed);
        await using var engine = SqlDatabaseEngine.Create("stored-oracle", new()
        {
            MaintenanceInterval = TimeSpan.FromHours(1)
        });
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await using var writer = await db.CreateSessionAsync();
        await Execute(session, "CREATE TYPE mood AS ENUM ('sad','glad')");
        await Execute(session, """
            CREATE TABLE t(id INT,part INT,gone VARCHAR(10),k INT,a TINYINT,b SMALLINT,c BIGINT,
                n NUMERIC,r REAL,x DOUBLE PRECISION,f BOOLEAN,s TEXT COLLATE binary,
                ci TEXT COLLATE case_insensitive,ai TEXT COLLATE case_accent_insensitive,ch CHAR(8),
                d DATE,tm TIME,ts TIMESTAMP,tz TIMESTAMPTZ,duration INTERVAL,u UUID,bin BYTEA,
                j JSON,jb JSONB,items INT[],m mood,pt GEOMETRY,geo GEOGRAPHY,body TEXT)
            """);
        if (clustered) { await Execute(session, "CREATE CLUSTERED INDEX ix ON t(id DESC,part DESC)"); }
        for (int i = 1; i <= 48; i++)
        {
            string[] fields =
            [
                "'gone'", $"{random.Next(7)}", "-128", "32767", "4294967296",
                i % 2 == 0 ? "1.50" : "1.5", "0.125",
                i % 4 == 0 ? "10000000000000000" : i % 4 == 2 ? "-10000000000000000" : "0.5",
                i % 2 == 0 ? "TRUE" : "FALSE", i % 2 == 0 ? "'😀'" : "'\uE000'",
                i % 3 == 0 ? "'AB'" : "'ab'", i % 2 == 0 ? "'é'" : "'E'", "'abc '",
                "DATE '2024-06-01'", "TIME '15:45:00'", "TIMESTAMP '2024-06-01 15:45:00'",
                "TIMESTAMPTZ '2024-06-01 15:45:00+03:00'", "INTERVAL '1 hour'",
                "CAST('01234567-89ab-cdef-0123-456789abcdef' AS UUID)", "X'00FF01'",
                "'[1]'", "'[2.00]'", "ARRAY[1,2]", "'glad'", "ST_Point(1,2)",
                "ST_Point(1,2,4326)::GEOGRAPHY", i == 1 ? "RPAD('large',12000,'x')" : "'small'"
            ];
            if (i != 1)
            {
                for (int j = 0; j < fields.Length; j++)
                {
                    if (random.Next(4) == 0) { fields[j] = "NULL"; }
                }
            }
            await Execute(session, $"INSERT INTO t VALUES({i},{i % 4},{string.Join(',', fields)})");
        }
        await Execute(session, "ALTER TABLE t DROP COLUMN gone");
        await Execute(session, "ALTER TABLE t ADD COLUMN tail INT DEFAULT 7");
        await Execute(session, "ALTER TABLE t ADD COLUMN extra INT");
        await Execute(session, "ALTER TABLE t ALTER COLUMN tail SET DEFAULT 11");
        await Execute(session, "UPDATE t SET tail=NULL,extra=9 WHERE id%5=0");
        await Execute(session, "INSERT INTO t(id,part,k,tail) VALUES(49,1,4,8)");
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await Execute(writer, "UPDATE t SET tail=100 WHERE id%7=0");
        await Execute(writer, "DELETE FROM t WHERE id=1");
        await Execute(writer, "INSERT INTO t(id,part,k) VALUES(50,3,100)");

        string[] terms =
        [
            "k>=@p", "@p<k", "part=3", "k BETWEEN 1 AND 5", "k IN (NULL,2,3)", "k IS NULL",
            "f", "a=-128", "b>100", "c<>12", "x<=1.5", "r=0.125", "n=1.50", "n>=1",
            "s<'\uE000'", "s='😀'", "ci='AB'", "ai='e'", "ch='abc'", "bin=X'00FF01'",
            "tail IS NOT NULL", "tail=7", "extra IS NULL", "d>=DATE '2024-06-01'",
            "tm>=TIME '14:59:59'", "ts<TIMESTAMP '2024-07-01 00:00:00'",
            "tz=TIMESTAMPTZ '2024-06-01 12:45:00+00:00'", "duration>=INTERVAL '1 hour'",
            "u IS NULL", "body='small'", "items IS NULL", "m IS NOT NULL",
            "j IS NULL", "jb IS NOT NULL", "pt IS NULL", "geo IS NOT NULL", "k*2>5"
        ];
        string[] keys = ["k", "n", "ci", "ai", "f", "s", "ch", "part", "k,ci", "tail,extra"];
        string[] totals =
        [
            "COUNT(*)", "COUNT(k),SUM(k),MIN(k),MAX(k),AVG(k)",
            "SUM(n),AVG(n),COUNT(n)", "MIN(ts),MAX(d),MIN(tm),MAX(tz),MIN(duration)",
            "SUM(x),AVG(r),MIN(x),MAX(r)", "SUM(a),SUM(b),SUM(c),COUNT(bin),COUNT(u)",
            "COUNT(body),COUNT(items),COUNT(m),COUNT(pt),COUNT(geo),COUNT(j),COUNT(jb)",
            "MIN(s),MAX(s),MIN(ci),MAX(ai)", "SUM(tail),COUNT(extra)", "COUNT(*),SUM(part)"
        ];

        // Act and assert. Change parameter values while reusing plans. Compare rows in delivered order.
        var paths = new List<string>();
        for (int i = 0; i < 1_024; i++)
        {
            if (i == 512) { await transaction.RollbackAsync(); }
            string where = string.Join(" AND ", Enumerable.Range(0, random.Next(1, 5)).Select(_ => Pick(terms)));
            string key = Pick(keys);
            string sql = random.Next(5) switch
            {
                0 => $"SELECT id,part,k,n,tail,extra FROM t WHERE {where}",
                1 => $"SELECT {key},{Pick(totals)} FROM t WHERE {where} GROUP BY {key}",
                2 => $"SELECT COUNT(*) FILTER (WHERE {where}),SUM(n) FILTER (WHERE {Pick(terms)}) FROM t",
                3 => $"SELECT {Pick(totals)} FROM t WHERE {where}",
                _ => $"SELECT {key},COUNT(*) FILTER (WHERE {where}),SUM(k) FROM t GROUP BY {key}"
            };
            await Compare(session, sql, new() { ["p"] = random.Next(7) }, paths, seed);
        }
        paths.ShouldContain("aggregate");
        paths.ShouldContain("filter");
        foreach (string sql in new[]
        {
            "SELECT COUNT(*),SUM(part),MIN(id),MAX(id) FROM t WHERE part=3",
            "SELECT k,COUNT(*),SUM(n) FROM t WHERE tail>0 GROUP BY k",
            "SELECT o.id,(SELECT SUM(i.k) FROM t i WHERE i.part=o.part) FROM t o WHERE o.k>4"
        })
        {
            await Compare(session, sql);
            await Compare(session, "EXPLAIN ANALYZE " + sql);
        }

        string Pick(string[] choices) => choices[random.Next(choices.Length)];
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered comparisons, extrema and group keys keep boundary values")]
    public async Task ExecuteAsync_ScalarBoundaries_ShouldPreserveRepresentatives()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("stored-borders", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        int next = 0;
        var paths = new List<string>();
        foreach (var (type, values) in Domains())
        {
            string table = $"t{next++}";
            await Execute(session, $"CREATE TABLE {table}(id INT,k {type})");
            for (int i = 0; i < values.Length; i++)
            {
                await session.ExecuteAsync($"INSERT INTO {table} VALUES(@id,@k)",
                    new Dictionary<string, object?> { ["id"] = i, ["k"] = values[i] }, CancellationToken.None);
            }
            await Execute(session, $"INSERT INTO {table} SELECT id,k FROM {table}");

            // Act and assert. A row's identity makes equal counts with different matching rows observable.
            foreach (string op in new[] { "=", "<>", "<", "<=", ">", ">=" })
            {
                foreach (object? value in values)
                {
                    await Compare(session, $"SELECT id FROM {table} WHERE k {op} @k", new() { ["k"] = value }, paths);
                }
            }
            if (type is "BIGINT" or "REAL" or "NUMERIC")
            {
                foreach (double probe in new[] { 9007199254740992d, 1.5d, double.NaN })
                {
                    await Compare(session, $"SELECT id FROM {table} WHERE k>@p", new() { ["p"] = probe });
                }
            }
            await Compare(session, $"SELECT k,COUNT(*) FROM {table} GROUP BY k");
            await Compare(session, $"SELECT MIN(k),MAX(k),COUNT(k) FROM {table}", paths: paths);
        }
        paths.ShouldContain("aggregate");
        paths.ShouldContain("filter");
    }

    private static IEnumerable<(string Type, object?[] Values)> Domains()
    {
        yield return ("TINYINT", [null, sbyte.MinValue, (sbyte)0, sbyte.MaxValue]);
        yield return ("SMALLINT", [null, short.MinValue, (short)0, short.MaxValue]);
        yield return ("INT", [null, int.MinValue, 0, int.MaxValue]);
        yield return ("BIGINT", [null, long.MinValue, 0L, 9007199254740993L, long.MaxValue]);
        yield return ("NUMERIC", [null, decimal.MinValue, 0m, 1.5m, 1.50m, decimal.MaxValue]);
        yield return ("REAL", [null, float.NaN, -0f, 0f, float.MinValue, float.MaxValue, float.PositiveInfinity]);
        yield return ("DOUBLE PRECISION", [null, double.NaN, double.NegativeInfinity, double.MinValue,
            -0d, 0d, double.Epsilon, double.MaxValue, double.PositiveInfinity]);
        yield return ("BOOLEAN", [null, false, true]);
        yield return ("DATE", [null, DateOnly.MinValue, DateOnly.MaxValue]);
        yield return ("TIME", [null, TimeOnly.MinValue, TimeOnly.MaxValue]);
        yield return ("TIMESTAMP", [null, DateTime.MinValue, DateTime.MaxValue]);
        yield return ("TIMESTAMPTZ", [null, DateTimeOffset.MinValue, DateTimeOffset.MaxValue,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromHours(5))]);
        yield return ("INTERVAL", [null, TimeSpan.MinValue, TimeSpan.Zero, TimeSpan.MaxValue]);
        yield return ("UUID", [null, Guid.Empty, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")]);
        yield return ("BYTEA", [null, Array.Empty<byte>(), new byte[] { 0, 255 }, new byte[] { 255 }]);
        yield return ("CHAR(5)", [null, "", "a", "a ", "ab"]);
        foreach (string collation in new[] { "binary", "case_insensitive", "case_accent_insensitive" })
        {
            yield return ("TEXT COLLATE " + collation, [null, "", "a\0", "a", "A", "á", "😀", "\uE000"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A false part skips an error or call and an unknown part does not")]
    public async Task ExecuteAsync_AndBoundary_ShouldRespectErrorsAndCalls()
    {
        // Arrange
        var calls = new List<int>();
        var builder = SqlDatabaseEngine.CreateBuilder("stored-calls");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int id) =>
        {
            calls.Add(id);
            return id;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE SEQUENCE s");
        await Execute(session, "CREATE TABLE t(id INT,k INT,z INT)");
        await Execute(session, "INSERT INTO t VALUES (1,-1,0),(2,NULL,0),(3,1,0)");

        // Act and assert
        await Compare(session, "SELECT id FROM t WHERE id<0 AND 1/z>0");
        await Compare(session, "SELECT id FROM t WHERE 1/z>0 AND id<0", error: "CS02001");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1);
        await Compare(session, "SELECT id FROM t WHERE k>0 AND 1/z>0", error: "CS02001");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(2);
        await Compare(session, "SELECT id FROM t WHERE id=3 AND 1/z>0", error: "CS02001");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(3);

        var paths = new List<string>();
        SqlPlanExecutor.StoredReadObserver.Value = paths.Add;
        try
        {
            var result = await Rows(session, "SELECT id FROM t WHERE k>0 AND observe(id)>0 AND nextval('s')>0");
            result.Single()[0].ShouldBe(3);
            calls.ShouldBe([2, 3]);
            (await Rows(session, "SELECT currval('s')")).Single()[0].ShouldBe(2L);
            calls.Clear();
            await Rows(session, "SELECT id FROM t WHERE observe(id)>0 AND nextval('s')>0 AND k>0");
            calls.ShouldBe([1, 2, 3]);
            (await Rows(session, "SELECT currval('s')")).Single()[0].ShouldBe(5L);
        }
        finally { SqlPlanExecutor.StoredReadObserver.Value = null; }
        paths.ShouldContain("filter");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cancelled filter stops before the next page of rejected rows")]
    public async Task ExecuteAsync_CancelBeforeRejectedRows_ShouldBoundWork()
    {
        // Arrange. Only the first row reaches the function. No projection has to check cancellation.
        using var stop = new CancellationTokenSource();
        var builder = SqlDatabaseEngine.CreateBuilder("stored-cancel");
        builder.Functions.Add(SqlScalarFunction.Create("cancel_read", (int id) =>
        {
            stop.Cancel();
            return id;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(id INT)");
        await Execute(session, "INSERT INTO t SELECT n FROM GENERATE_SERIES(1,1000) AS g(n)");
        int firstPage = 1;
        using (var scan = db.DataStorage.GetUnitIterator(db.Catalog.Tables.Single().ObjectId))
        {
            scan.MoveNext().ShouldBeTrue();
            var page = scan.Current.PageId;
            while (scan.MoveNext() && scan.Current.PageId == page) { firstPage++; }
        }

        // Act
        var paths = new List<string>();
        SqlPlanExecutor.StoredReadObserver.Value = paths.Add;
        OperationCanceledException failure;
        try
        {
            failure = await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(
                "SELECT id FROM t WHERE id=1 AND cancel_read(id)<0", cancellationToken: stop.Token));
        }
        finally { SqlPlanExecutor.StoredReadObserver.Value = null; }

        // Assert
        paths.ShouldContain("filter");
        failure.CancellationToken.ShouldBe(stop.Token);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeInRange(1L, (long)Math.Min(firstPage, 256));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Typed SUM overflows on the first excessive transition only")]
    public async Task ExecuteAsync_SumOverflow_ShouldRespectRejectedRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("stored-overflow", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(id INT,v NUMERIC)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,@v),(2,NULL),(3,1),(4,-1)",
            new Dictionary<string, object?> { ["v"] = decimal.MaxValue }, CancellationToken.None);

        // Act and assert
        var paths = new List<string>();
        await Compare(session, "SELECT SUM(v) FROM t", paths: paths, error: "CS02002");
        // A transition failure still drains the predicates on the rest of the input.
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(4);
        await Compare(session, "SELECT SUM(v) FROM t WHERE id<3");
        await Compare(session, "SELECT SUM(v) FROM t WHERE id<=3", error: "CS02002");
        await Compare(session, "SELECT SUM(v) FROM t WHERE id<>3");
        await Compare(session, "SELECT SUM(v) FROM t WHERE 1/(4-id)>=0", error: "CS02001");
        await Compare(session, "SELECT id FROM t WHERE id>1 AND v*2>1");
        await Compare(session, "SELECT id FROM t WHERE v*2>1 AND id>1", error: "CS02002");
        await Compare(session, "SELECT SUM(v) FILTER (WHERE id<>3) FROM t");
        await Compare(session, "SELECT COUNT(v),SUM(v),AVG(v),COUNT(*) FROM t WHERE id<>1");
        await Compare(session, "SELECT AVG(v),SUM(v),COUNT(*) FROM t", error: "CS02002");
        paths.ShouldContain("aggregate");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A rejected row can contain damage in another value")]
    public async Task ExecuteAsync_InvalidUtf8_ShouldReportOnlyOnDemand()
    {
        // Arrange. Keep the component boundaries, stamps and object id intact.
        await using var engine = SqlDatabaseEngine.Create("stored-damage", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(id INT,s TEXT COLLATE binary)");
        await Execute(session, "INSERT INTO t VALUES (1,'ok'),(2,'broken'),(3,'ok')");
        StorageUnit damaged;
        using (var scan = db.DataStorage.GetUnitIterator(db.Catalog.Tables.Single().ObjectId))
        {
            scan.MoveNext().ShouldBeTrue();
            scan.MoveNext().ShouldBeTrue();
            damaged = scan.Current;
        }
        byte[] bytes = damaged.Data.ToArray();
        int offset = bytes.AsSpan().IndexOf("broken"u8);
        offset.ShouldBeGreaterThan(0);
        bytes[offset] = 0x80;
        using (var write = db.DataStorage.BeginTransaction())
        {
            db.DataStorage.UpdateRow(write, damaged.PageId, damaged.SlotIndex, bytes);
            write.Commit();
        }

        // Act and assert
        (await Rows(session, "SELECT s FROM t WHERE id<>2")).Length.ShouldBe(2);
        (await Rows(session, "SELECT MIN(s) FROM t WHERE id<>2")).Single()[0].ShouldBe("ok");
        foreach (string sql in new[] { "SELECT MIN(s) FROM t", "SELECT COUNT(*) FROM t WHERE s='ok'" })
        {
            var failure = await Should.ThrowAsync<DatabaseCorruptionException>(() => Rows(session, sql));
            failure.Code.ShouldBe("CK06003");
            failure.PageId.ShouldBe(damaged.PageId);
            var cause = failure.InnerException.ShouldBeOfType<StorageCorruptionException>();
            cause.SlotIndex.ShouldBe(damaged.SlotIndex);
            cause.Message.ShouldContain("dbo.t", Case.Sensitive);
            cause.InnerException.ShouldBeOfType<DatabaseTypeException>().Message.ShouldStartWith("CK02016:", Case.Sensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A repeated key after hash spill retains its original partition")]
    public async Task ExecuteAsync_SpilledGroups_ShouldPreserveOrderAndCharges()
    {
        string root = Path.Combine(Path.GetTempPath(), "sql-stored-spill-" + Guid.NewGuid().ToString("N"));
        TempTestDirectory.Create(root);
        try
        {
            // Arrange. Hot keys first, then more distinct keys than the grant can hold.
            await using var engine = SqlDatabaseEngine.Create("stored-spill", new()
            {
                TempDirectory = root,
                StatementMemoryBudget = 262_144,
                StatementTempSpaceQuota = 67_108_864
            });
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await Execute(session, "CREATE TABLE t(k INT,x INT)");
            for (int first = 0; first < 16_000; first += 200)
            {
                await Execute(session, $"INSERT INTO t SELECT CASE WHEN n<512 THEN n%3 ELSE n%7500 END,n%17 " +
                    $"FROM GENERATE_SERIES({first},{first + 199}) AS g(n)");
            }

            // Act and assert
            var paths = new List<string>();
            await Compare(session, "SELECT k,COUNT(*),SUM(x) FILTER(WHERE x>2) FROM t GROUP BY k", paths: paths);
            paths.ShouldContain("aggregate");
            var metrics = session.LastStatementMetrics!;
            SqlHashSpillMetrics.For(metrics).ShouldNotBeNull().Batches.ShouldBeGreaterThan(0);
            metrics.HashMemoryBytes.ShouldBe(0);
            metrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A suspended scan retains its snapshot and large values")]
    [InlineData(false, IsolationLevel.ReadCommitted, false)]
    [InlineData(false, IsolationLevel.ReadCommitted, true)]
    [InlineData(true, IsolationLevel.Snapshot, false)]
    [InlineData(true, IsolationLevel.Snapshot, true)]
    public async Task ExecuteAsync_WriterDuringRead_ShouldKeepVisibleVersions(
        bool clustered, IsolationLevel isolation, bool rollback)
    {
        // Arrange. Pause on the first record and replace a value later on the same page.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var builder = SqlDatabaseEngine.CreateBuilder("stored-snapshot");
        builder.Functions.Add(SqlScalarFunction.Create("pause_read", (int id) =>
        {
            if (paused.TrySetResult()) { resume.Wait(token); }
            return id;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(token);
        var db = await engine.CreateDatabaseAsync("db", token);
        await using var reader = await db.CreateSessionAsync(token);
        await using var writer = await db.CreateSessionAsync(token);
        string key = clustered ? "PRIMARY KEY CLUSTERED" : "";
        await Execute(reader, $"CREATE TABLE t(id INT {key},k INT,body TEXT)");
        await Execute(reader, "INSERT INTO t VALUES(1,1,'first'),(2,2,RPAD('old',12000,'x')),(3,3,'third')");
        await Execute(reader, "INSERT INTO t SELECT n,1,'other' FROM GENERATE_SERIES(4,600) AS g(n)");
        await using var change = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await Execute(writer, "UPDATE t SET body='new',k=0 WHERE id=2");
        await Execute(writer, "DELETE FROM t WHERE id IN (3,599)");
        await Execute(writer, "INSERT INTO t VALUES(601,4,'added')");
        await using var transaction = await reader.BeginTransactionAsync(isolation, token);
        var paths = new List<string>();
        SqlPlanExecutor.StoredReadObserver.Value = paths.Add;

        // Act. Commit or roll back changes while the reader holds its confirmed copy.
        var pending = DedicatedTestTask.Run(() =>
            Rows(reader, "SELECT id,body FROM t WHERE k>0 AND pause_read(id)>0"), token);
        try
        {
            await Task.WhenAny(pending, paused.Task).WaitAsync(token);
            paused.Task.IsCompletedSuccessfully.ShouldBeTrue();
            if (rollback) { await change.RollbackAsync(token); }
            else { await change.CommitAsync(token); }
            db.Coordinator.RunVersionPurgePass(token);
        }
        finally
        {
            resume.Set();
            SqlPlanExecutor.StoredReadObserver.Value = null;
        }

        // Assert. The next statement refreshes only at READ COMMITTED.
        var rows = await pending.WaitAsync(token);
        paths.ShouldContain("filter");
        rows.Select(r => (int)r[0]!).Order().ShouldBe(Enumerable.Range(1, 600));
        rows.Single(r => Equals(r[0], 2))[1].ShouldBe("old" + new string('x', 11997));
        long expected = rollback || isolation == IsolationLevel.Snapshot ? 600 : 598;
        const string count = "SELECT COUNT(*) FROM t WHERE k>0";
        await using var kept = (DatabaseResultSet)await reader.ExecuteAsync(count, cancellationToken: token);
        await Execute(reader, "INSERT INTO t VALUES(602,5,'own')");
        (await Rows(reader, count)).Single()[0].ShouldBe(expected + 1);
        int delivered = 0;
        await foreach (var row in kept.GetRowsAsync(token))
        {
            row.GetInt64(0).ShouldBe(expected);
            delivered++;
        }
        delivered.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordinary aggregate inputs borrow a heap record only for decoding")]
    public async Task ExecuteAsync_BorrowedInput_ShouldKeepExpressionAndDistinctEvaluation()
    {
        // Arrange. Span several pages, including duplicates across page boundaries.
        await using var engine = SqlDatabaseEngine.Create("stored-decode", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(id INT,k INT,v NUMERIC)");
        await Execute(session, "INSERT INTO t SELECT n,n%7,n/100.0 FROM GENERATE_SERIES(1,2000) AS g(n)");

        // Act and assert. The ordinary evaluator still computes each expression and owns DISTINCT.
        foreach (string sql in new[]
        {
            "SELECT SUM(k*v) FROM t",
            "SELECT COUNT(DISTINCT k) FROM t",
            "SELECT SUM(k*v) FILTER (WHERE id%2=1) FROM t"
        })
        {
            var paths = new List<string>();
            await Compare(session, sql, paths: paths);
            paths.ShouldContain("decode", sql);
        }
        await Compare(session, "SELECT SUM(k/(id-1000)) FROM t", error: "CS02001");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A typed total prices filtered heap rows separately")]
    public async Task ExecuteAsync_TypedTotal_ShouldPreferAScanForBroadRanges()
    {
        // Arrange. Equal quantities fetch neighbours, consecutive products fetch distant rows.
        await using var engine = SqlDatabaseEngine.Create("stored-cost", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(qty INT,product INT,v INT)");
        await Execute(session, "INSERT INTO t SELECT MOD(n,4),MOD(n*7919,12000),n " +
            "FROM GENERATE_SERIES(0,11999) g(n)");
        await Execute(session, "CREATE INDEX tq ON t(qty)");
        await Execute(session, "CREATE INDEX tp ON t(product)");

        // Act and assert. An expression input keeps the ordinary scan price.
        await Check("SUM(v)", "qty=1", "TableScan");
        await Check("SUM(v)", "product<2400", "TableScan");
        await Check("SUM(v)", "product<600", "IndexSeek");
        await Check("SUM(v+1)", "product<2400", "IndexSeek");

        async Task Check(string total, string condition, string expected)
        {
            string sql = $"EXPLAIN SELECT {total} FROM t WHERE {condition}";
            var plan = await Rows(session, sql);
            plan.Single(row => row[2] is "IndexSeek" or "TableScan")[2].ShouldBe(expected, sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Four adjacent rows per BIGINT key do not hide poor reuse")]
    public async Task ExecuteAsync_AdjacentGroups_ShouldStopRememberingKeys()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("stored-runs", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k BIGINT,v INT)");
        await Execute(session, "INSERT INTO t SELECT n/4,MOD(n,31) " +
            "FROM GENERATE_SERIES(0,19999) g(n)");

        // Act
        var paths = new List<string>();
        await Compare(session, "SELECT k,SUM(v) FROM t GROUP BY k", paths: paths);

        // Assert
        paths.Count(path => path == "group cache disabled").ShouldBe(1);
    }

    private static async Task Compare(SqlDatabaseSession session, string sql,
        Dictionary<string, object?>? parameters = null, List<string>? paths = null, int seed = 0,
        string? error = null)
    {
        string message = $"seed={seed} {sql}";
        try
        {
            SqlPlanExecutor.DisableStoredReads.Value = true;
            var reference = await Read();
            var before = session.LastStatementMetrics!;
            SqlPlanExecutor.DisableStoredReads.Value = false;
            if (paths is not null) { SqlPlanExecutor.StoredReadObserver.Value = paths.Add; }
            var result = await Read();
            var after = session.LastStatementMetrics!;
            result.Error.ShouldBe(reference.Error, message);
            result.Rows.Count.ShouldBe(reference.Rows.Count, message);
            for (int i = 0; i < result.Rows.Count; i++)
            {
                var row = result.Rows[i];
                var expected = reference.Rows[i];
                row.Length.ShouldBe(expected.Length, message);
                for (int j = 0; j < row.Length; j++)
                {
                    if (!Same(row[j], expected[j]))
                    {
                        throw new InvalidOperationException($"Row {i}, column {j} got {row[j]}, expected {expected[j]}.");
                    }
                }
            }
            after.RecordsExamined.ShouldBe(before.RecordsExamined, message);
            after.BaseRowsFetched.ShouldBe(before.BaseRowsFetched, message);
            after.IndexEntriesRead.ShouldBe(before.IndexEntriesRead, message);
            after.RowReads.ShouldBe(before.RowReads, message);
            after.JoinCandidatePairs.ShouldBe(before.JoinCandidatePairs, message);
            after.AccessPath.ShouldBe(before.AccessPath, message);
            after.PeakHashMemoryBytes.ShouldBe(before.PeakHashMemoryBytes, message);
            var first = SqlHashSpillMetrics.For(before);
            var second = SqlHashSpillMetrics.For(after);
            (second?.PhysicalBytes).ShouldBe(first?.PhysicalBytes, message);
            (second?.Batches).ShouldBe(first?.Batches, message);
        }
        catch (Exception exception) { throw new InvalidOperationException(message, exception); }
        finally
        {
            SqlPlanExecutor.DisableStoredReads.Value = false;
            SqlPlanExecutor.StoredReadObserver.Value = null;
        }

        async Task<(List<object?[]> Rows, string? Error)> Read()
        {
            var rows = new List<object?[]>();
            try
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
                await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                {
                    rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
                }
            }
            catch (DatabaseException failure) when (error is not null)
            {
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(error, message);
                return (rows, failure.Message);
            }
            error.ShouldBeNull(message);
            return (rows, null);
        }
    }

    private static bool Same(object? actual, object? expected)
        => actual?.GetType() == expected?.GetType() && (actual switch
        {
            decimal x => decimal.GetBits(x).SequenceEqual(decimal.GetBits((decimal)expected!)),
            float x => BitConverter.SingleToInt32Bits(x) == BitConverter.SingleToInt32Bits((float)expected!),
            double x => BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits((double)expected!),
            DateTimeOffset x => x.EqualsExact((DateTimeOffset)expected!),
            byte[] bytes => bytes.SequenceEqual((byte[])expected!),
            _ => Equals(actual, expected)
        });
}
