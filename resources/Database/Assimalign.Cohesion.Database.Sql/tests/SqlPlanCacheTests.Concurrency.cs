using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPlanCacheTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - DDL between a matching key and use forces a new binding (#1780)")]
    public async Task ExecuteAsync_ConcurrencyPublicationDuringLookup_ShouldRetryBinding()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("cache-publication", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        const string sql = "SELECT * FROM t";
        await ExecuteAsync(writer, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES (1)");
        await WarmAsync(writer, sql);
        bool? hit = null;
        database.PlanCache.BeforeValidation = () => { entered.Set(); release.Wait(token); };
        database.PlanCache.Planned = (_, reused) => hit = reused;
        var query = DedicatedTestTask.Run(() => ReadAsync(reader, sql, token: token), token);

        // Act
        try
        {
            entered.Wait(token);
            await ExecuteAsync(writer, "ALTER TABLE t ADD extra INT DEFAULT 9");
        }
        finally { database.PlanCache.BeforeValidation = null; release.Set(); }

        // Assert
        var actual = await query;
        actual.Compare(await ReferenceAsync(writer, sql));
        actual.Rows.Single().ShouldBe(new object?[] { 1, 9 });
        hit.ShouldBe(false);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A publication during parameter binding discards the cached layout")]
    private async Task ExecuteAsync_ConcurrentSpecialization_ShouldRetryBinding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("cache-retry", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        await ExecuteAsync(writer, "CREATE TABLE t(id INT PRIMARY KEY)", "INSERT INTO t VALUES(1)");
        const string sql = "SELECT * FROM t WHERE id>=@p ORDER BY id";
        var args = new Dictionary<string, object?> { ["p"] = 1 };
        await WarmAsync(writer, sql, args);
        bool? hit = null;
        database.PlanCache.Planned = (_, value) => hit = value;
        SqlPlanner.OrderedPrecheck = _ => { entered.Set(); release.Wait(token); };
        var query = DedicatedTestTask.Run(() => ReadAsync(reader, sql, args, token), token);
        try
        {
            entered.Wait(token);
            await ExecuteAsync(writer, "ALTER TABLE t ADD extra INT DEFAULT 9");
        }
        finally { SqlPlanner.OrderedPrecheck = null; release.Set(); }
        var actual = await query;
        actual.Compare(await ReferenceAsync(writer, sql, args));
        actual.Rows.Single().ShouldBe(new object?[] { 1, 9 });
        hit.ShouldBe(false);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An old reader cannot use or poison a post-TRUNCATE entry (#1780)")]
    public Task ExecuteAsync_ConcurrencyOldSnapshot_ShouldKeepRetiredOwner()
        => CheckOldSnapshotAsync(readCommitted: false);

    [Fact(DisplayName = "Cohesion Test [Sql] - Read committed pins the statement owner during a concurrent TRUNCATE")]
    private Task ExecuteAsync_ConcurrencyOldSnapshot_ShouldKeepStatementOwner()
        => CheckOldSnapshotAsync(readCommitted: true);

    private async Task CheckOldSnapshotAsync(bool readCommitted)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("cache-owner", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        string sql = readCommitted ? "SELECT * FROM t WHERE id>=@p" : "SELECT * FROM t";
        var args = readCommitted ? new Dictionary<string, object?> { ["p"] = 1 } : null;
        if (readCommitted) { await ExecuteAsync(reader, "BEGIN ISOLATION LEVEL READ COMMITTED"); }
        await ExecuteAsync(writer, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES (1)");
        await WarmAsync(writer, sql, args);
        var before = await ReferenceAsync(writer, sql, args);
        SqlQueryExecutor.BeforePlan = _ => { entered.Set(); release.Wait(token); };
        var query = DedicatedTestTask.Run(() => ReadAsync(reader, sql, args, token), token);

        // Act
        try
        {
            entered.Wait(token);
            SqlQueryExecutor.BeforePlan = null;
            await ExecuteAsync(writer, "TRUNCATE t", "INSERT INTO t VALUES (2)");
            await WarmAsync(writer, sql, args);
        }
        finally { SqlQueryExecutor.BeforePlan = null; release.Set(); }

        // Assert
        (await query).Compare(before);
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        var current = await ReadAsync(reader, sql, args);
        current.Compare(await ReferenceAsync(writer, sql, args));
        current.Rows.Single()[0].ShouldBe(2);
        hits.ShouldBe([true]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Concurrent sessions observe a coherent column generation and private parameters (#1780)")]
    public async Task ExecuteAsync_ConcurrencyStress_ShouldMatchEachBoundSnapshot()
    {
        // Arrange. A racing read may bind immediately before or after the ADD.
        // A second read in the same round must see the newly published shape.
        const int readers = 3, rounds = 20;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        using var barrier = new Barrier(readers + 1);
        await using var engine = SqlDatabaseEngine.Create("cache-stress", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await ExecuteAsync(writer, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES (0)");
        const string sql = "SELECT @who AS actor,* FROM t";
        var bound = new AsyncLocal<List<string>?>();
        SqlQueryExecutor.AfterPlan = (_, plan) =>
        {
            if (plan is SqlSelectPlan select) { bound.Value!.AddRange(select.Table.Columns.Select(c => c.Name)); }
        };
        try
        {
            // Act
            var tasks = Enumerable.Range(1, readers).Select(actor => DedicatedTestTask.Run(async () =>
            {
                try
                {
                    await using var session = await database.CreateSessionAsync(token);
                    for (int i = 1; i <= rounds; i++)
                    {
                        barrier.SignalAndWait(token);
                        await CheckAsync(session, i, actor, racing: true);
                        barrier.SignalAndWait(token);
                        await CheckAsync(session, i, actor, racing: false);
                    }
                }
                catch { timeout.Cancel(); throw; }
            }, token)).ToList();
            tasks.Add(DedicatedTestTask.Run(async () =>
            {
                try
                {
                    for (int i = 1; i <= rounds; i++)
                    {
                        barrier.SignalAndWait(token);
                        await ExecuteAsync(writer, $"ALTER TABLE t ADD c{i} INT DEFAULT {i}");
                        barrier.SignalAndWait(token);
                    }
                }
                catch { timeout.Cancel(); throw; }
            }, token));
            await Task.WhenAll(tasks);
        }
        finally { SqlQueryExecutor.AfterPlan = null; }

        // Assert against the table image used at the binding boundary, including
        // the value supplied by this reader and every historical default.
        async Task CheckAsync(SqlDatabaseSession session, int round, int actor, bool racing)
        {
            var columns = new List<string>();
            bound.Value = columns;
            var result = await ReadAsync(session, sql, new Dictionary<string, object?> { ["who"] = actor }, token);
            result.Status.ShouldBe(DatabaseResultStatus.Success);
            columns.Count.ShouldBeInRange(racing ? round : round + 1, round + 1);
            columns.ShouldBe(Enumerable.Range(0, columns.Count).Select(i => i == 0 ? "id" : $"c{i}"));
            result.Columns.Select(c => c.Name).ShouldBe(columns.Prepend("actor"));
            result.Rows.Single().ShouldBe(Enumerable.Range(0, columns.Count).Prepend(actor).Cast<object?>().ToArray());
        }
    }
}
