using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A spatial or full-text index build moves its sorted input to temporary files when the
/// statement's memory budget refuses it. The index must be the one an unlimited build stores.
/// </summary>
[Collection(SqlTimingCollection.Name)]
public sealed class SqlPostingBuildSpillTests : IDisposable
{
    private const string planar = "CREATE INDEX ix ON t USING SPATIAL(g) WITH (xmin=-60,ymin=-60,xmax=60,ymax=60)";
    private const string earth = "CREATE INDEX ix ON t USING SPATIAL(e)";
    private const string words = "CREATE INDEX ix ON t USING FULLTEXT(body,title)";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "cohesion-sql-posting-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_temp)) { Directory.Delete(_temp, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Posting build: Should store the same index with and without temporary files")]
    [InlineData(planar)]
    [InlineData(earth)]
    [InlineData(words)]
    public async Task CreateIndex_InputOverBudget_ShouldStoreTheSameIndex(string ddl)
    {
        // Arrange
        await using var roomy = SqlDatabaseEngine.Create("roomy", new());
        await using var tight = SqlDatabaseEngine.Create("tight", Tight(196608));
        var expected = await roomy.CreateDatabaseAsync("db");
        var actual = await tight.CreateDatabaseAsync("db");
        await using var reference = await expected.CreateSessionAsync();
        await using var session = await actual.CreateSessionAsync();
        await SeedAsync(reference, 1200);
        await SeedAsync(session, 1200);

        // Act
        await ExecuteAsync(reference, ddl);
        SqlSortSpillMetrics.For(reference.LastStatementMetrics!).ShouldBeNull();
        await ExecuteAsync(session, ddl);

        // Assert
        var spill = SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
        spill.Runs.ShouldBeGreaterThan(2);
        spill.PeakBytes.ShouldBeGreaterThan(0);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(196608);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        var entries = await EntriesAsync(expected, reference);
        entries.Count.ShouldBeGreaterThan(3000);
        (await EntriesAsync(actual, session)).ShouldBe(entries);
        FileCount().ShouldBe(0);
        await ExecuteAsync(session, "UPDATE t SET g=e::text::geometry,body='heron',e=NULL WHERE id=7");
        await ExecuteAsync(session, "DELETE FROM t WHERE id<5");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Posting build: Should store the same index wherever the budget is used up")]
    public async Task CreateIndex_EveryRefusalPoint_ShouldStoreTheSameIndex()
    {
        // Arrange. The smallest budget refuses: the build takes 64 KiB and its sort needs 64 KiB more.
        await using var roomy = SqlDatabaseEngine.Create("roomy", new());
        var expected = await roomy.CreateDatabaseAsync("db");
        await using var reference = await expected.CreateSessionAsync();
        await SeedAsync(reference, 250);
        var entries = new Dictionary<string, List<string>>();
        foreach (var ddl in new[] { planar, words })
        {
            await ExecuteAsync(reference, ddl);
            entries[ddl] = await EntriesAsync(expected, reference);
            await ExecuteAsync(reference, "DROP INDEX ix ON t");
        }

        var points = new HashSet<long>();
        for (int budget = 131040; budget < 240000; budget += 4001)
        {
            await using var engine = SqlDatabaseEngine.Create("tight", Tight(budget));
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await SeedAsync(session, 250);
            foreach (var ddl in entries.Keys)
            {
                // Act
                if (budget < 131072) { await RefuseAsync(session, ddl, "CS05067"); continue; }
                await ExecuteAsync(session, ddl);

                // Assert
                points.Add(SqlSortSpillMetrics.For(session.LastStatementMetrics!)?.PeakBytes ?? 0);
                (await EntriesAsync(database, session)).ShouldBe(entries[ddl], $"{ddl} with {budget} bytes");
                await ExecuteAsync(session, "DROP INDEX ix ON t");
            }
            FileCount().ShouldBe(0);
        }
        points.Count.ShouldBeGreaterThan(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Posting build: Should release files, memory and pages when it fails after a spill")]
    [InlineData(planar, false)]
    [InlineData(words, false)]
    [InlineData(planar, true)]
    [InlineData(words, true)]
    public async Task CreateIndex_FailureAfterSpill_ShouldLeaveNothing(string ddl, bool cancel)
    {
        // Arrange. A cancelled build stops between two batches, a refused one at the quota.
        var options = Tight(196608);
        if (!cancel) { options.StatementTempSpaceQuota = 65536; }
        await using var engine = SqlDatabaseEngine.Create("tight", options);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 1200);
        using var stop = new CancellationTokenSource();
        ulong owner = 0;
        int files = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "owner-reserved") { owner = database.Catalog.CaptureTableReclamations().Single().ObjectId; }
            if (cancel && stage == "chunk-committed") { files = FileCount(); stop.Cancel(); }
        };

        // Act
        try
        {
            if (cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(ddl, cancellationToken: stop.Token));
                files.ShouldBeGreaterThan(0);
            }
            else { await RefuseAsync(session, ddl, "CK05002"); }
        }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }

        // Assert
        FileCount().ShouldBe(0);
        await ReclamationWait.WaitDoneAsync(database, [owner], CancellationToken.None);
        database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        await ExecuteAsync(session, "DELETE FROM t WHERE id>20");
        await ExecuteAsync(session, ddl);
        SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Posting build: Should rebuild both kinds over budget when the table is rewritten")]
    [InlineData("ALTER TABLE t ALTER COLUMN id TYPE BIGINT USING id*2")]
    [InlineData(null)]
    public async Task RewriteTable_InputOverBudget_ShouldRebuildTheSameIndexes(string? alter)
    {
        // Arrange. The engine rewrites a table by itself, without a session.
        await using var roomy = SqlDatabaseEngine.Create("roomy", new());
        await using var tight = SqlDatabaseEngine.Create("tight", Tight(196608));
        var results = new List<List<object?[]>>();
        foreach (var engine in new[] { roomy, tight })
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await SeedAsync(session, 1200);
            await ExecuteAsync(session, planar);
            await ExecuteAsync(session, words.Replace("ix", "words"));
            int builds = 0, spilled = 0;
            bool held = false;
            SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
            {
                held |= FileCount() > 0;
                if (stage == "posting-installed")
                {
                    builds++;
                    spilled += held ? 1 : 0;
                    held = false;
                }
            };

            // Act
            try
            {
                if (alter is null) { await database.RewriteTableAsync("dbo", "t", CancellationToken.None); }
                else { await ExecuteAsync(session, alter); }
            }
            finally { SqlPlanExecutor.IndexBuildBoundary = null; }

            // Assert
            builds.ShouldBe(2);
            spilled.ShouldBe(engine == tight ? 2 : 0);
            FileCount().ShouldBe(0);
            var rows = await RowsAsync(session, "SELECT id FROM t WHERE ST_Intersects(g,ST_MakeEnvelope(-5,-5,5,5,4326)) ORDER BY id");
            session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
            rows.Count.ShouldBeGreaterThan(5);
            rows.AddRange(await RowsAsync(session, "SELECT id FROM t WHERE title @@ to_tsquery('simple','w3 & w5') ORDER BY id"));
            session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
            results.Add(rows);
        }
        results[1].ShouldBe(results[0]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Posting build: Should charge the statement for the buffers that read a spilled input")]
    public async Task Complete_AfterSpill_ShouldChargeTheReader()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("tight", Tight(196608));
        var metrics = new SqlStatementMetrics();
        using var input = new SqlPostingBuildInput(metrics, 196608, engine, CancellationToken.None);
        for (ulong reference = 1; reference <= 3000; reference++)
        {
            input.AddDocument(reference, 1);
            input.AddPosting(new PostingTerm(IndexKey.FromUInt64(reference % 7), ReadOnlyMemory<byte>.Empty), reference);
        }

        // Act
        input.Complete();

        // Assert
        SqlSortSpillMetrics.For(metrics).ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBeGreaterThanOrEqualTo(8192);
        input.Documents().Count().ShouldBe(3000);
        input.Postings().Count().ShouldBe(3000);
        input.Dispose();
        metrics.HashMemoryBytes.ShouldBe(0);
        FileCount().ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Posting build: Should keep the references in the memory that is left and build without it too")]
    [InlineData(planar)]
    [InlineData(words)]
    public async Task CreateIndex_BudgetWithoutReferences_ShouldStoreTheSameIndex(string ddl)
    {
        // Arrange
        await using var roomy = SqlDatabaseEngine.Create("roomy", new());
        var expected = await roomy.CreateDatabaseAsync("db");
        await using var reference = await expected.CreateSessionAsync();
        await SeedAsync(reference, 1200);
        await ExecuteAsync(reference, ddl);
        long peak = reference.LastStatementMetrics!.PeakHashMemoryBytes;
        await using var tight = SqlDatabaseEngine.Create("tight", Tight(peak - 1));
        var actual = await tight.CreateDatabaseAsync("db");
        await using var session = await actual.CreateSessionAsync();
        await SeedAsync(session, 1200);

        // Act
        await ExecuteAsync(session, ddl);

        // Assert: the rows lie on fewer than 256 pages, so their references take one grant of 256 groups.
        SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldBeNull();
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(peak - 256 * 16 - 32);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        reference.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await EntriesAsync(actual, session)).ShouldBe(await EntriesAsync(expected, reference));
    }

    private SqlDatabaseEngineOptions Tight(long budget)
        => new() { StatementMemoryBudget = budget, TempDirectory = _temp, StatementTempSpaceQuota = 16 * 1024 * 1024 };

    private int FileCount() => Directory.Exists(_temp) ? Directory.GetFiles(_temp, "*.ctmp").Length : 0;

    private static async Task SeedAsync(SqlDatabaseSession session, int count)
    {
        var random = new Random(20261226);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,g GEOMETRY(GEOMETRY,4326),e GEOGRAPHY,body TEXT,title VARCHAR(200))");
        foreach (var batch in Enumerable.Range(0, count).Chunk(100))
        { await ExecuteAsync(session, "INSERT INTO t VALUES" + string.Join(',', batch.Select(Row))); }

        string Row(int id)
        {
            if (id % 97 == 0) { return $"({id},NULL,NULL,NULL,NULL)"; }
            if (id % 89 == 0) { return $"({id},'POINT EMPTY','POLYGON EMPTY','',' ')"; }
            double x = random.Next(-560, 560) / 10.0, y = random.Next(-560, 560) / 10.0, size = random.Next(1, 60) / 10.0;
            string shape = string.Create(CultureInfo.InvariantCulture,
                $"'POLYGON(({x} {y},{x + size} {y},{x + size} {y + size},{x} {y + size},{x} {y}))'");
            return $"({id},{shape},{shape},'{Text(12)}','{Text(4)}')";
        }

        // Some words start with another word, and some take up to 182 bytes.
        string Text(int length) => string.Join(' ', Enumerable.Range(0, random.Next(1, length)).Select(_ =>
            random.Next(12) == 0 ? "w1" + new string('é', random.Next(1, 90)) : "w" + random.Next(60)));
    }

    // One line for each posting: its term, the row version, the row's length and the positions.
    private static async Task<List<string>> EntriesAsync(SqlDatabase database, SqlDatabaseSession session)
    {
        database.IndexManager.TryGetPosting(database.Catalog.Tables.Single().ObjectId, "ix", out var posting).ShouldBeTrue();
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var entries = new List<string> { posting.GetCounters(IndexKey.FromUInt64(1)).ToString() };
        foreach (var term in posting.EnumerateTerms(IndexKeyRange.All, includeEmpty: true))
        {
            await using var cursor = posting.OpenCursor(transaction.Context.Snapshot, term);
            while (await cursor.MoveNextAsync(CancellationToken.None))
            {
                ulong reference = cursor.CurrentEntryReference;
                entries.Add($"{Convert.ToHexString(term.Encoded.Span)} {reference:X} " +
                    $"{posting.GetDocumentLength(transaction.Context.Snapshot, reference)} {Convert.ToHexString(cursor.CurrentPayload.Span)}");
            }
        }
        await transaction.CommitAsync(CancellationToken.None);
        return entries;
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code, failure.Message);
    }
}
