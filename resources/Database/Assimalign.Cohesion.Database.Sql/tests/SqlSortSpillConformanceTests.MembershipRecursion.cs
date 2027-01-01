using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Independent window filter vectors transfer their shared parameter at the archived grant refusal (#1789)")]
    [InlineData(1048576, 0, false)] [InlineData(1048576, 67108864, false)]
    [InlineData(262144, 0, true)] [InlineData(262144, 67108864, true)]
    [InlineData(131072, 0, true)] [InlineData(131072, 67108864, true)]
    [InlineData(65536, 0, true)] [InlineData(65536, 67108864, true)]
    public async Task ExecuteAsync_WindowMembershipCacheTransfer_ShouldPreserveArchivedBoundary(long grant, long quota, bool archiveRefused)
    {
        // Arrange. The archive returned one row of 18 zeros at 1 MiB and CS05067
        // when the window released its grant at each smaller budget, for both quotas.
        var builder = SqlDatabaseEngine.CreateBuilder("pending-vector");
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.TempDirectory = Path.Combine(_root, "pending");
        builder.Options.StatementTempSpaceQuota = quota;
        var token = CancellationToken.None;
        await using var engine = await builder.BuildAsync(token);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE vals(v TEXT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO vals VALUES ('z')", cancellationToken: token);
        var parameters = new Dictionary<string, object?> { ["w"] = new string('z', 12288) };
        string sql = "SELECT " + string.Join(",", Enumerable.Range(0, 18)
            .Select(i => $"COUNT(*) FILTER (WHERE v IN (SELECT @w WHERE {i}={i})) OVER () AS n{i}")) + " FROM vals";

        // Act and assert
        if (archiveRefused && quota == 0)
        {
            var failure = await Should.ThrowAsync<SqlExecutionException>(async () =>
                await session.ExecuteAsync(sql, parameters, token));
            failure.Diagnostics[0].Code.ShouldBe("CS05067");
            failure.Message.ShouldBe($"The statement memory budget of {grant} bytes was exceeded.");
        }
        else
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, token);
            int rows = 0;
            await foreach (var row in result.GetRowsAsync(token))
            {
                for (int index = 0; index < 18; index++) { row.GetInt64(index).ShouldBe(0); }
                rows++;
            }
            rows.ShouldBe(1);
        }
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Membership and recursion preserve archived results and charge DML subqueries (#1789, #1828)")]
    [InlineData(SqlRecursiveSpillCorpus.FittingGrant, SqlRecursiveSpillCorpus.AmpleQuota)]
    [InlineData(SqlRecursiveSpillCorpus.SmallGrant, SqlRecursiveSpillCorpus.AmpleQuota)]
    [InlineData(SqlRecursiveSpillCorpus.SmallGrant, 0L)]
    public async Task ExecuteAsync_MembershipAndRecursiveCorpus_ShouldMatchArchivedResults(long grant, long quota)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("membership-recursion");
        builder.Options.TempDirectory = Path.Combine(_root, "spill");
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = quota;
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => { calls++; return value; }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        session.Database.Catalog.ForceValueSortForTest = true;
        await SqlRecursiveSpillCorpus.SeedAsync(session);
        var differences = new List<string>();

        foreach (var (name, sql) in SqlRecursiveSpillCorpus.Statements())
        {
            // Act
            await using var transaction = await session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
            calls = 0;
            var actual = await SqlRecursiveSpillCorpus.ObserveAsync(session, sql);
            int observedCalls = calls;
            await transaction.RollbackAsync(CancellationToken.None);

            // Assert. Both small-quota columns of the independently built 79c035a5
            // archive produced the same codes, counts and first diagnostics.
            var archived = ArchivedMembershipOrRecursion(name);
            bool oversized = name is "oversize-vector" or "oversize-recursive";
            bool refused = grant == SqlRecursiveSpillCorpus.SmallGrant && archived.SmallCode != "ok" &&
                quota == 0 && name != "ordered-child";
            var expected = refused
                ? (archived.SmallCode, $"The statement memory budget of {grant} bytes was exceeded.", archived.SmallExamined, archived.SmallCalls)
                : ("ok", archived.Values, archived.Examined, archived.Calls);
            if (oversized && refused)
            {
                expected = ("CK05002", "Temporary storage growth exceeds the statement physical-byte quota.", archived.SmallExamined, archived.SmallCalls);
            }
            // These four DML sources completed on the archive at 256 KiB.
            // Their first refused SELECT admission now stops the scan at either temp quota.
            if (grant == SqlRecursiveSpillCorpus.SmallGrant)
            {
                long? dmlExamined = name switch
                {
                    "update" => 2980,
                    "delete" => 3642,
                    "correlated-update" => 2981,
                    "correlated-delete" => 3643,
                    _ => null,
                };
                if (dmlExamined.HasValue)
                { expected = ("CS05067", $"The statement memory budget of {grant} bytes was exceeded.", dmlExamined.Value, 0); }
            }
            // A group gives an input row back when it has read it. So the list of its subquery takes ten more values.
            if (refused && name == "correlated-having") { expected = expected with { Item3 = 11151 }; }
            string values = actual.Code == "ok" && name.StartsWith("plan-", StringComparison.Ordinal)
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actual.Values))) : actual.Values;
            var observed = (actual.Code, values, actual.Examined, observedCalls);
            if (observed != expected) { differences.Add($"{name}: expected {expected}, got {observed}"); }
        }
        differences.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Direct COUNT over membership-filtered rows completes as its derived-table twin does (#1789)")]
    [InlineData(262144L)]
    [InlineData(1048576L)]
    public async Task ExecuteAsync_MembershipFilteredCount_ShouldMatchDerivedTable(long grant)
    {
        // Arrange
        const int population = 200000;
        const string source = " FROM big b WHERE b.i < 20000 AND b.i IN (SELECT i FROM big)";
        await using var engine = await CreateWindowAsync("membership-filtered-count", grant, quota: SqlRecursiveSpillCorpus.AmpleQuota);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE big(i BIGINT, c BIGINT, s VARCHAR(20))");
        for (int start = 0; start < population; start += 1000)
        {
            var values = Enumerable.Range(start, 1000).Select(i =>
            {
                int category = (i * 7919) % 200;
                return $"({i},{category},'c{category}')";
            });
            await session.ExecuteAsync("INSERT INTO big VALUES " + string.Join(',', values));
        }

        // Act
        var direct = await SqlRecursiveSpillCorpus.ObserveAsync(session, "SELECT COUNT(*)" + source);
        var derived = await SqlRecursiveSpillCorpus.ObserveAsync(session, "SELECT COUNT(*) FROM (SELECT b.i" + source + ") q");

        // Assert. Both forms consumed the spilled child. The passing rows of the direct group wait in a file.
        direct.ShouldBe(("ok", "20000", 2L * population));
        derived.ShouldBe(("ok", "20000", 2L * population));
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - EXPLAIN ANALYZE attributes physical vector and recursive spill to the owning node (#1789)")]
    [InlineData(SqlRecursiveSpillCorpus.FittingGrant)]
    [InlineData(SqlRecursiveSpillCorpus.SmallGrant)]
    public async Task ExecuteAsync_AnalyzedMembershipAndRecursion_ShouldAttributeSpillDetail(long grant)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("explain-spill", new()
        {
            TempDirectory = Path.Combine(_root, "analyze"),
            StatementMemoryBudget = grant,
            StatementTempSpaceQuota = SqlRecursiveSpillCorpus.AmpleQuota,
        });
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await SqlRecursiveSpillCorpus.SeedAsync(session);
        foreach (var (name, sql) in SqlRecursiveSpillCorpus.Statements().Where(item => item.Name is "materialized-child" or "ordered-child" or "deep"))
        {
            // Act
            var actual = await SqlRecursiveSpillCorpus.ObserveAsync(session, "EXPLAIN ANALYZE " + sql);

            // Assert. 79c035a5 refused all three analyzed queries with CS05067 at 262144.
            actual.Code.ShouldBe("ok", actual.Values);
            actual.Examined.ShouldBe(name == "deep" ? 0 : 8199);
            if (grant == SqlRecursiveSpillCorpus.FittingGrant)
            {
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actual.Values))).ShouldBe(name == "deep"
                    ? "BF038F7EEE1557E88080C0EC48B7D099A604A48A8FB323D297154E11843DFDB4"
                    : "FB03F6B0D2ACEA92A35BC89301D3A265CE8297E0B6CB5BD3E82987089E6FEE16");
            }
            else if (name == "ordered-child")
            {
                actual.Values.ShouldNotContain("spill_partitions=", Case.Sensitive);
            }
            else
            {
                string owner = actual.Values.Split('|').Where(row => row.Contains("spill_partitions=", StringComparison.Ordinal)).ShouldHaveSingleItem();
                owner.StartsWith(name == "deep" ? "2,1,RecursiveUnion," : "1,0,Select,dbo.vals,", StringComparison.Ordinal).ShouldBeTrue();
                owner.ShouldMatch(@"spilled_bytes=[1-9]\d*; spill_partitions=[1-9]\d*; spill_passes=[1-9]\d*");
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A spooled membership input reports its bytes on the subquery (#1789)")]
    [InlineData(67108864L, 67108864L)]
    [InlineData(262144L, 67108864L)]
    [InlineData(262144L, 0L)]
    public async Task ExecuteAsync_SpooledMembershipInput_ShouldKeepSpillDetailOnChild(long grant, long quota)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("analyzed-membership-input", new()
        {
            TempDirectory = Path.Combine(_root, "input"),
            StatementMemoryBudget = grant,
            StatementTempSpaceQuota = quota,
        });
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await SqlRecursiveSpillCorpus.SeedAsync(session);
        const string archived = "0,NULL,Subqueries,NULL,NULL,NULL,NULL,NULL|1,0,Select,dbo.vals,NULL,filter=False; order_keys=0; order_by=[]; distinct=False; limit=; offset=,NULL,8192|2,1,TableScan,dbo.vals,NULL,NULL,NULL,8192|3,0,Constant,NULL,NULL,filter=False; order_keys=0; order_by=[]; distinct=False; limit=; offset=,NULL,NULL";

        // Act
        var actual = await SqlRecursiveSpillCorpus.ObserveAsync(session, "EXPLAIN ANALYZE SELECT 42 IN (SELECT i FROM vals)");

        // Assert. At either temp quota 79c035a5 refused after the 2731st input row at 262144.
        if (quota == 0)
        {
            actual.ShouldBe(("CS05067", "The statement memory budget of 262144 bytes was exceeded.", 2731L));
        }
        else if (grant == 67108864)
        {
            actual.ShouldBe(("ok", archived, 8192L));
        }
        else
        {
            actual.Code.ShouldBe("ok", actual.Values);
            actual.Examined.ShouldBe(8192);
            string owner = actual.Values.Split('|').Where(row => row.Contains("spilled_bytes=", StringComparison.Ordinal)).ShouldHaveSingleItem();
            owner.ShouldStartWith("1,0,Select,dbo.vals,");
            owner.ShouldMatch(@"spilled_bytes=[1-9]\d*; spill_partitions=[1-9]\d*; spill_passes=[1-9]\d*");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Membership and recursion use the reached callbacks, casts, SQL functions and checked domains (#1789)")]
    [InlineData("callback")] [InlineData("cast")] [InlineData("function")] [InlineData("domain")]
    public async Task ExecuteAsync_IdentityObservingCatalog_ShouldPreserveMembershipAndRecursion(string definition)
    {
        foreach (long grant in new[] { SqlRecursiveSpillCorpus.SmallGrant, SqlRecursiveSpillCorpus.FittingGrant })
        {
            // Arrange
            var builder = SqlDatabaseEngine.CreateBuilder("identity-spill");
            builder.Options.TempDirectory = Path.Combine(_root, definition);
            builder.Options.StatementMemoryBudget = grant;
            builder.Options.StatementTempSpaceQuota = SqlRecursiveSpillCorpus.AmpleQuota;
            if (definition == "callback") { builder.Functions.Add(SqlScalarFunction.Create("text_identity", (string value) => value)); }
            if (definition == "cast")
            {
                builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
                    static value => value ? 1 : 0, SqlCastContext.Explicit));
            }
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
            await SqlRecursiveSpillCorpus.SeedAsync(session);
            if (definition == "function") { await session.ExecuteAsync("CREATE FUNCTION unused(x INT) RETURNS INT IMMUTABLE RETURN x", cancellationToken: CancellationToken.None); }
            if (definition == "domain") { await session.ExecuteAsync("CREATE DOMAIN positive AS INT CHECK(VALUE>0)", cancellationToken: CancellationToken.None); }
            foreach (var (name, sql) in SqlRecursiveSpillCorpus.Statements().Where(item => item.Name is "materialized-child" or "ordered-child" or "deep"))
            {
                string predicate = definition switch
                {
                    "callback" => "text_identity('x')='x'",
                    "cast" => "CAST(TRUE AS INT)=1",
                    "function" => "unused(1)=1",
                    _ => "CAST(1 AS positive)=1",
                };
                string reached = name == "deep" ? sql + " WHERE " + predicate :
                    sql.Replace(" ORDER BY p.i", $" WHERE {predicate} ORDER BY p.i", StringComparison.Ordinal);

                // Act
                var actual = await SqlRecursiveSpillCorpus.ObserveAsync(session, sql);
                var restricted = await SqlRecursiveSpillCorpus.ObserveAsync(session, reached);

                // Assert
                var archived = ArchivedMembershipOrRecursion(name);
                actual.ShouldBe(("ok", archived.Values, archived.Examined), sql);
                var expected = grant == SqlRecursiveSpillCorpus.SmallGrant
                    ? (archived.SmallCode, "The statement memory budget of 262144 bytes was exceeded.", archived.SmallExamined)
                    : ("ok", archived.Values, archived.Examined);
                restricted.ShouldBe(expected, reached);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Membership and recursive temp exhaustion preserve the archived error and attach the quota cause (#1789)")]
    [InlineData(0L)] [InlineData(8192L)]
    public async Task ExecuteAsync_InsufficientTempQuota_ShouldAttachCauseToGrantRefusal(long quota)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("membership-recursive-quota", new()
        {
            TempDirectory = Path.Combine(_root, "quota"),
            StatementMemoryBudget = SqlRecursiveSpillCorpus.SmallGrant,
            StatementTempSpaceQuota = quota,
        });
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await SqlRecursiveSpillCorpus.SeedAsync(session);
        foreach (var (name, sql) in SqlRecursiveSpillCorpus.Statements().Where(item => item.Name is "materialized-child" or "deep"))
        {
            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql, cancellationToken: CancellationToken.None).AsTask());

            // Assert. The archived binary refused at both quotas with the same message.
            var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe("CS05067");
            diagnostic.Message.ShouldBe("The statement memory budget of 262144 bytes was exceeded.");
            string owner = name == "deep" ? nameof(SqlRecursiveSpool) : nameof(SqlMembershipVector);
            Exception? current = failure;
            while (current is not null && !current.Data.Contains(owner)) { current = current.InnerException; }
            current.ShouldNotBeNull().Data[owner].ShouldBeOfType<StorageTempException>().Code.ShouldBe("CK05002");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Membership over a derived result preserves the first diagnostic and ordered callback trace (#1789)")]
    [InlineData(524288L, 0L)]
    [InlineData(524288L, SqlRecursiveSpillCorpus.AmpleQuota)]
    [InlineData(SqlRecursiveSpillCorpus.FittingGrant, SqlRecursiveSpillCorpus.AmpleQuota)]
    public async Task ExecuteAsync_MembershipOverDerivedChild_ShouldPreserveArchivedWork(long grant, long quota)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("derived-membership");
        builder.Options.TempDirectory = Path.Combine(_root, "derived");
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = quota;
        int calls = 0;
        ulong digest = 0;
        builder.Functions.Add(SqlScalarFunction.Create("obs", (int value) =>
        {
            calls++;
            digest = unchecked(digest * 16777619 + (uint)value);
            return value;
        }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await SqlRecursiveSpillCorpus.SeedAsync(session);

        // Act
        var actual = await SqlRecursiveSpillCorpus.ObserveAsync(session,
            "SELECT p.k IN (SELECT obs(d.k) FROM (SELECT k FROM vals WHERE i<4200) d) FROM probes p ORDER BY p.i");

        // Assert. At both quotas 79c035a5 refused before the first invocation at 524288.
        if (quota == 0)
        {
            actual.ShouldBe(("CS05067", "The statement memory budget of 524288 bytes was exceeded.", 8192L));
            calls.ShouldBe(0);
            digest.ShouldBe(0UL);
        }
        else
        {
            actual.ShouldBe(("ok", "NULL|NULL|True|NULL|NULL|True|True", 8199L));
            calls.ShouldBe(3150);
            digest.ShouldBe(13673141116390506812UL);
        }

        if (grant == SqlRecursiveSpillCorpus.FittingGrant)
        {
            // The child encounters a SQL fault after 2475 calls. Preserve the same first
            // diagnostic and prefix even when the rest of the membership input would fit.
            calls = 0;
            digest = 0;
            var fault = await SqlRecursiveSpillCorpus.ObserveAsync(session,
                "SELECT p.k IN (SELECT CASE WHEN i=3300 THEN 1/(i-3300) ELSE obs(k) END FROM vals) FROM probes p ORDER BY p.i");
            fault.ShouldBe(("CS02001", "Division by zero: the right operand of '/' is zero.", 3301L));
            calls.ShouldBe(2475);
            digest.ShouldBe(7770780780147968265UL);
        }
    }

#if !DEBUG
    [PreparedAllocationTheory(DisplayName = "Cohesion Test [Sql] - Fitting membership and recursive plans match exact Linux x64 Release allocations (#1789)")]
    [InlineData("SELECT k IN (SELECT v FROM gates) FROM probes", 366080L)]
    [InlineData("SELECT k = ANY (SELECT v FROM gates WHERE p.i>0) FROM probes p", 1531392L)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n+1 FROM r WHERE n<4) SELECT n FROM r", 1704448L)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<4) SELECT n FROM r", 1676800L)]
#else
    [PreparedAllocationTheory(DisplayName = "Cohesion Test [Sql] - Fitting membership and recursive plans match exact Windows ARM64 Debug allocations (#1789)")]
    [InlineData("SELECT k IN (SELECT v FROM gates) FROM probes", 540160L)]
    [InlineData("SELECT k = ANY (SELECT v FROM gates WHERE p.i>0) FROM probes p", 2928640L)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n+1 FROM r WHERE n<4) SELECT n FROM r", 2388480L)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<4) SELECT n FROM r", 2360832L)]
#endif
    public async Task ExecuteAsync_FittingMembershipOrRecursion_ShouldKeepPreparedAllocationPin(string sql, long expected)
    {
        // Arrange. Both sets were measured with the statement context of #2319, which is 8 bytes smaller.
        // #1524 saves 24 bytes per table scan (72 in Debug): two and eight scans per execution.
        // #2272 takes LINQ and its closures off the path of a statement.
        var builder = SqlDatabaseEngine.CreateBuilder("fitting-membership-recursion");
        builder.Options.TempDirectory = Path.Combine(_root, "allocation-spill");
        builder.Options.StatementMemoryBudget = SqlRecursiveSpillCorpus.FittingGrant;
        builder.Options.StatementTempSpaceQuota = SqlRecursiveSpillCorpus.AmpleQuota;
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => value));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlRecursiveSpillCorpus.SeedAsync(session);

        // Act
        long bytes = await SqlRecursiveSpillCorpus.MeasureAllocationsAsync(database, session, sql);

        // Assert
        bytes.ShouldBe(expected);
    }

    private sealed class PreparedAllocationTheoryAttribute : TheoryAttribute
    {
        public PreparedAllocationTheoryAttribute()
        {
#if !DEBUG
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            { Skip = "The exact Release allocation measurements require Linux x64."; }
#else
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            { Skip = "The exact Debug allocation measurements require Windows ARM64."; }
#endif
        }
    }

    private readonly record struct ArchivedSpillOutcome(string Values, long Examined, int Calls,
        string SmallCode, long SmallExamined, int SmallCalls);

    private static ArchivedSpillOutcome ArchivedMembershipOrRecursion(string name) => name switch
    {
        // Every correlated comparison scanned the child once for each of the seven probes.
        _ when name.StartsWith("correlated ", StringComparison.Ordinal) =>
            ArchivedMembershipOrRecursion(name["correlated ".Length..]) with { Examined = 57351, SmallExamined = 2981 },
        "correlated-where" => new("3|6|7", 57351, 0, "CS05067", 2981, 0),
        "correlated-having" => new("-2,1|2,1|5,1", 57351, 0, "CS05067", 11141, 0),
        "correlated-on" => new("3|6|7", 57353, 0, "CS05067", 2982, 0),
        "correlated-case" => new("2|1|3|1|1|3|3", 57351, 0, "CS05067", 3643, 0),
        "correlated-update" => new("3:1,NULL|2,-3|3,20|4,3|5,8|6,20|7,20", 57351, 0, "ok", 57351, 0),
        "correlated-delete" => new("3:1,NULL|3,2|6,-2|7,5", 57351, 0, "ok", 57351, 0),
        "IN" or "= ANY" or "= SOME" or "mixed" => new("NULL|NULL|True|NULL|NULL|True|True", 8199, 0, "CS05067", 2980, 0),
        "NOT IN" or "<> ALL" or "!= ALL" => new("NULL|NULL|False|NULL|NULL|False|False", 8199, 0, "CS05067", 2980, 0),
        "<> ANY" or "!= ANY" or "<> SOME" or "!= SOME" => new("NULL|True|True|True|True|True|True", 8199, 0, "CS05067", 2980, 0),
        "< ANY" or "< SOME" => new("NULL|True|True|True|NULL|True|NULL", 8199, 0, "CS05067", 2980, 0),
        "<= ANY" or "<= SOME" => new("NULL|True|True|True|NULL|True|True", 8199, 0, "CS05067", 2980, 0),
        "> ANY" or "> SOME" => new("NULL|NULL|True|True|True|NULL|True", 8199, 0, "CS05067", 2980, 0),
        ">= ANY" or ">= SOME" => new("NULL|NULL|True|True|True|True|True", 8199, 0, "CS05067", 2980, 0),
        "= ALL" => new("NULL|False|False|False|False|False|False", 8199, 0, "CS05067", 2980, 0),
        "< ALL" => new("NULL|NULL|False|False|False|False|False", 8199, 0, "CS05067", 2980, 0),
        "<= ALL" => new("NULL|NULL|False|False|False|NULL|False", 8199, 0, "CS05067", 2980, 0),
        "> ALL" => new("NULL|False|False|False|NULL|False|False", 8199, 0, "CS05067", 2980, 0),
        ">= ALL" => new("NULL|False|False|False|NULL|False|NULL", 8199, 0, "CS05067", 2980, 0),
        "nonnull" => new("NULL,NULL|False,True|True,False|False,True|False,True|True,False|True,False", 16391, 0, "CS05067", 3642, 0),
        "empty" => new("False,True|False,True|False,True|False,True|False,True|False,True|False,True", 16391, 0, "ok", 16391, 0),
        "only-null" => new("NULL|NULL|NULL|NULL|NULL|NULL|NULL", 8199, 0, "CS05067", 4097, 0),
        "constant" => new("NULL,NULL|False,True|True,False|False,True|False,True|False,True|False,True", 16391, 0, "CS05067", 2731, 0),
        "materialized-child" => new("NULL|NULL|True|NULL|NULL|True|True", 8199, 0, "CS05067", 8192, 0),
        "ordered-child" => new("NULL|False|False|False|NULL|False|NULL", 8199, 0, "CS05067", 8192, 0),
        "collation" => new("True,False", 16384, 0, "CS05067", 2622, 0),
        "where" => new("3|6|7", 8199, 0, "CS05067", 2980, 0),
        "having" => new("-2,1|2,1|5,1", 8199, 0, "CS05067", 2980, 0),
        "on" => new("3|6|7", 8201, 0, "CS05067", 2980, 0),
        "case" => new("2|1|3|1|1|3|3", 8199, 0, "CS05067", 3642, 0),
        "correlated" => new("NULL|False|True|False|False|True|True", 57351, 43008, "CS05067", 3643, 2731),
        "sequence" => new("NULL|NULL|True|NULL|NULL|True|True:224", 57351, 0, "CS05067", 2976, 0),
        "update" => new("3:1,NULL|2,-3|3,20|4,3|5,8|6,20|7,20", 8199, 0, "ok", 8199, 0),
        "delete" => new("3:1,NULL|3,2|6,-2|7,5", 8199, 0, "ok", 8199, 0),
        "deep" => new("1500,1125750", 0, 0, "CS05067", 0, 0),
        "cycle" => new("1500,1124250", 0, 0, "CS05067", 0, 0),
        "anchors" => new("3|1|5|3|7|5|9|7|9", 0, 0, "ok", 0, 0),
        "breadth" => new("8195,33562627", 8192, 0, "CS05067", 2006, 0),
        // The archive read the table for every row. WHERE n < 4096 leaves 4,095 of them.
        "join" => new("8191,33550336", 8190, 0, "CS05067", 3028, 0),
        "window" => new("1,4|2,3|3,2|4,1", 0, 0, "CS05067", 0, 0),
        "order" => new("0|1|2|3|4096|4097|4098|4096|4097|4098", 8192, 0, "CS05067", 2021, 0),
        "oversize-vector" => new("False", 8192, 0, "CS05067", 8, 0),
        "oversize-recursive" => new("25", 0, 0, "CS05067", 0, 0),
        "plan-membership" => new("A11C7BC69C66075157CB5757BCB65CE43DEA0326F014B8D20E76C3BBD0CEA28E", 0, 0, "ok", 0, 0),
        "plan-recursion" => new("2A24D0E6C17767875342D1020CEF70CB23CA5C219C1982BD385835854D434488", 0, 0, "ok", 0, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };
}
