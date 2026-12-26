using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Definition statements wait for each other on the definition lease instead of refusing.
/// </summary>
[Collection("SQL namespace DDL interlock")]
public sealed class SqlDefinitionLeaseWaitTests
{
    private const string replacement = "replace function";

    // Each kind: whether it rewrites definitions, the objects it needs, and its statement.
    private static readonly (string Name, bool Definition, string[] Seed, string Sql)[] _kinds =
    [
        ("create view", true, [], "CREATE VIEW v{0} AS SELECT id FROM t"),
        ("drop view", true, ["CREATE VIEW dv{0} AS SELECT id FROM t"], "DROP VIEW dv{0}"),
        ("create function", true, [], "CREATE FUNCTION f{0}(p INT) RETURNS INT RETURN p + 1"),
        ("create domain", true, [], "CREATE DOMAIN dom{0} AS INT"),
        ("create enum", true, [], "CREATE TYPE en{0} AS ENUM ('a', 'b')"),
        ("alter enum", true, ["CREATE TYPE ae{0} AS ENUM ('a')"], "ALTER TYPE ae{0} ADD VALUE 'b'"),
        ("rename enum value", true, ["CREATE TYPE ev{0} AS ENUM ('a')", "CREATE TABLE evt{0}(e ev{0})"], "ALTER TYPE ev{0} RENAME VALUE 'a' TO 'z'"),
        ("drop type", true, ["CREATE TYPE dt{0} AS ENUM ('a')"], "DROP TYPE dt{0}"),
        ("create schema", true, [], "CREATE SCHEMA cs{0}"),
        ("drop schema", true, ["CREATE SCHEMA ds{0}", "CREATE TABLE ds{0}.inner_t(id INT)"], "DROP SCHEMA ds{0} CASCADE"),
        (replacement, true, ["CREATE FUNCTION fr{0}(p INT) RETURNS INT RETURN p + 1"], "CREATE OR REPLACE FUNCTION fr{0}(p INT) RETURNS INT RETURN p + 2"),
        ("rename table", false, ["CREATE TABLE rn{0}(id INT)"], "ALTER TABLE rn{0} RENAME TO rnx{0}"),
        ("drop table", false, ["CREATE TABLE dtab{0}(id INT)"], "DROP TABLE dtab{0}"),
        ("create table", false, [], "CREATE TABLE ct{0}(id INT)"),
        ("create index", false, ["CREATE TABLE it{0}(id INT)"], "CREATE INDEX ix{0} ON it{0}(id)"),
        ("create table as", false, [], "CREATE TABLE cta{0} AS SELECT id FROM t"),
        ("create sequence", false, [], "CREATE SEQUENCE cq{0}"),
        ("alter sequence", false, ["CREATE SEQUENCE aq{0}"], "ALTER SEQUENCE aq{0} CACHE 2"),
        ("drop sequence", false, ["CREATE SEQUENCE dq{0}"], "DROP SEQUENCE dq{0}"),
        ("truncate", false, ["CREATE TABLE tr{0}(id INT)", "INSERT INTO tr{0} VALUES (1)"], "TRUNCATE tr{0}"),
    ];

    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlDefinitionLeaseWaitTests"/> class.
    /// </summary>
    /// <param name="output">The test output.</param>
    public SqlDefinitionLeaseWaitTests(ITestOutputHelper output) { _output = output; }

    /// <summary>
    /// Gets each statement kind as the holder of the lease.
    /// </summary>
    public static TheoryData<string> Holders => new(_kinds.Select(kind => kind.Name));

    /// <summary>
    /// Every pair that conflicts on the lease waits in both orders, and both statements then run.
    /// </summary>
    /// <param name="holder">The kind that holds the lease.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Definition lease: each conflicting statement waits for the holder and then runs")]
    [MemberData(nameof(Holders))]
    public async Task ExecuteAsync_ConflictingDefinitionPair_ShouldWaitAndRun(string holder)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var engine = SqlDatabaseEngine.Create("definition-pairs", new());
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        await using var holderSession = await database.CreateSessionAsync(guard.Token);
        await using var waiterSession = await database.CreateSessionAsync(guard.Token);
        await Exec(holderSession, "CREATE TABLE t(id INT PRIMARY KEY)", guard.Token);
        await Exec(holderSession, "INSERT INTO t VALUES (1), (2), (3)", guard.Token);
        var held = _kinds.Single(kind => kind.Name == holder);
        int suffix = 0;
        int pairs = 0;

        try
        {
            foreach (var waiting in _kinds.Where(kind => held.Definition || kind.Definition))
            {
                // Act
                int first = ++suffix;
                int second = ++suffix;
                await RunPairAsync(holderSession, waiterSession, held, first, waiting, second, guard.Token);
                pairs++;
            }
        }
        finally
        {
            SqlDdlInterlock.DefinitionLeaseGranted = null;
            SqlDdlInterlock.DefinitionLeaseQueued = null;
        }

        // Assert
        pairs.ShouldBe(held.Definition ? _kinds.Length : _kinds.Count(kind => kind.Definition));
        _output.WriteLine($"DEFINITION_PAIRS|holder={holder}|pairs={pairs}");
    }

    /// <summary>
    /// A statement waiting for the lease honours the lock timeout and cancellation, and the
    /// session runs the next statement normally.
    /// </summary>
    /// <param name="expireLockTimeout">True to let the lock timeout expire; false to cancel.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Definition lease: a wait honours the lock timeout and cancellation")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LeaseWait_ShouldHonorLockTimeoutAndCancellation(bool expireLockTimeout)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        await using var engine = SqlDatabaseEngine.Create("definition-timeout", new());
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        await using var holder = await database.CreateSessionAsync(guard.Token);
        await using var waiter = await database.CreateSessionAsync(guard.Token);
        await Exec(holder, "CREATE TABLE t(id INT)", guard.Token);
        waiter.LockTimeout = expireLockTimeout ? TimeSpan.FromMilliseconds(50) : TimeSpan.Zero;
        using var pause = HoldFirstGrant(guard.Token);
        int queued = 0;
        SqlDdlInterlock.DefinitionLeaseQueued = (_, _) =>
        {
            queued++;
            if (!expireLockTimeout) { caller.Cancel(); }
        };
        Task definition = DedicatedTestTask.Run(() => pause.Run(() => Exec(holder, "CREATE VIEW v AS SELECT id FROM t", guard.Token)), guard.Token);
        try
        {
            pause.Entered.Wait(guard.Token);

            // Act / Assert
            if (expireLockTimeout)
            {
                var timeout = await Should.ThrowAsync<SqlTimeoutException>(() => Exec(waiter, "CREATE TABLE u(id INT)", caller.Token));
                timeout.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04044");
            }
            else
            {
                await Should.ThrowAsync<OperationCanceledException>(() => Exec(waiter, "CREATE TABLE u(id INT)", caller.Token));
            }
            queued.ShouldBe(1);
            definition.IsCompleted.ShouldBeFalse();
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            pause.Release();
            await definition.WaitAsync(guard.Token);
            await Exec(waiter, "CREATE TABLE u(id INT)", guard.Token);
            database.Catalog.TryGetTable("dbo", "u", out _).ShouldBeTrue();
        }
        finally
        {
            pause.Release();
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            try { await definition; } catch { }
        }
    }

    /// <summary>
    /// A transaction that holds a table lock and then asks for the lease, while a DDL statement
    /// holds the lease and waits for that table, is the deadlock victim and can try again.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: a replacement after a DDL wait on its table is the deadlock victim")]
    public async Task ExecuteAsync_ReplacementAfterDdlWait_ShouldBeDeadlockVictim()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-deadlock-ddl-first", new());
        var database = await engine.CreateDatabaseAsync("dd1", guard.Token);
        await using var replacer = await database.CreateSessionAsync(guard.Token);
        await using var truncator = await database.CreateSessionAsync(guard.Token);
        await Exec(replacer, "CREATE TABLE t(id INT PRIMARY KEY)", guard.Token);
        await Exec(replacer, "INSERT INTO t VALUES (1)", guard.Token);
        await Exec(replacer, "CREATE FUNCTION fr(p INT) RETURNS INT RETURN p + 1", guard.Token);
        using var waits = RecordLockWaits();
        var transaction = await replacer.BeginTransactionAsync(guard.Token);
        (await Rows(replacer, "SELECT id FROM t FOR SHARE", guard.Token)).Length.ShouldBe(1);
        var truncating = Exec(truncator, "TRUNCATE t", guard.Token);
        await WaitForLockWaitAsync(waits, "dd1", 1, truncating, guard.Token);

        // Act
        var victim = await Should.ThrowAsync<DatabaseTransactionDeadlockException>(() =>
            Exec(replacer, "CREATE OR REPLACE FUNCTION fr(p INT) RETURNS INT RETURN p + 2", guard.Token));
        await transaction.RollbackAsync(guard.Token);
        await truncating.WaitAsync(guard.Token);

        // Assert
        victim.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04065");
        victim.Message.ShouldContain("SQL definitions of database dd1");
        await using (var retry = await replacer.BeginTransactionAsync(guard.Token))
        {
            await Exec(replacer, "CREATE OR REPLACE FUNCTION fr(p INT) RETURNS INT RETURN p + 2", guard.Token);
            await retry.CommitAsync(guard.Token);
        }
        (await Scalar(replacer, "SELECT fr(1)", guard.Token)).ShouldBe(3L);
        (await Rows(replacer, "SELECT id FROM t", guard.Token)).ShouldBeEmpty();
    }

    /// <summary>
    /// A transaction that has replaced a function holds the lease, so a DDL statement waits for
    /// the transaction and never holds the lease while it waits for the transaction's table.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: DDL waits for a transaction that replaced a function, without a deadlock")]
    public async Task ExecuteAsync_DdlAfterReplacement_ShouldWaitForCommit()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-deadlock-replacement-first", new());
        var database = await engine.CreateDatabaseAsync("dd2", guard.Token);
        await using var replacer = await database.CreateSessionAsync(guard.Token);
        await using var truncator = await database.CreateSessionAsync(guard.Token);
        await Exec(replacer, "CREATE TABLE t(id INT PRIMARY KEY)", guard.Token);
        await Exec(replacer, "INSERT INTO t VALUES (1)", guard.Token);
        await Exec(replacer, "CREATE FUNCTION fr(p INT) RETURNS INT RETURN p + 1", guard.Token);
        var queued = new TaskCompletionSource<LockMode>(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (_, mode) => queued.TrySetResult(mode);
        try
        {
            var transaction = await replacer.BeginTransactionAsync(guard.Token);
            (await Rows(replacer, "SELECT id FROM t FOR SHARE", guard.Token)).Length.ShouldBe(1);
            await Exec(replacer, "CREATE OR REPLACE FUNCTION fr(p INT) RETURNS INT RETURN p + 2", guard.Token);

            // Act
            var truncating = Exec(truncator, "TRUNCATE t", guard.Token);
            (await queued.Task.WaitAsync(guard.Token)).ShouldBe(LockMode.Shared);
            truncating.IsCompleted.ShouldBeFalse();
            await transaction.CommitAsync(guard.Token);
            await truncating.WaitAsync(guard.Token);

            // Assert
            (await Scalar(replacer, "SELECT fr(1)", guard.Token)).ShouldBe(3L);
            (await Rows(replacer, "SELECT id FROM t", guard.Token)).ShouldBeEmpty();
        }
        finally { SqlDdlInterlock.DefinitionLeaseQueued = null; }
    }

    /// <summary>
    /// A second replacement of the same function waits for the transaction that staged the first
    /// one, so the staged commit succeeds and the waiting replacement applies after it.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: a replacement waits for a staged replacement of the same function")]
    public async Task ExecuteAsync_ReplacementAfterStagedReplacement_ShouldApplyAfterCommit()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-staged-same-function", new());
        var database = await engine.CreateDatabaseAsync("ds", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await using var other = await database.CreateSessionAsync(guard.Token);
        await Exec(writer, "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1", guard.Token);
        int changes = 0;
        database.Catalog.FunctionInvalidated += _ => Interlocked.Increment(ref changes);
        var queued = new TaskCompletionSource<LockMode>(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (_, mode) => queued.TrySetResult(mode);
        try
        {
            var transaction = await writer.BeginTransactionAsync(guard.Token);
            await Exec(writer, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2", guard.Token);

            // Act
            var replacing = Exec(other, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 3", guard.Token);
            (await queued.Task.WaitAsync(guard.Token)).ShouldBe(LockMode.Exclusive);
            replacing.IsCompleted.ShouldBeFalse();
            await transaction.CommitAsync(guard.Token);
            await replacing.WaitAsync(guard.Token);

            // Assert
            Volatile.Read(ref changes).ShouldBe(2);
            (await Scalar(writer, "SELECT advance(1)", guard.Token)).ShouldBe(4L);
            database.Coordinator.PairedTransactionCount.ShouldBe(0);
        }
        finally { SqlDdlInterlock.DefinitionLeaseQueued = null; }
    }

    /// <summary>
    /// DROP SCHEMA takes the lease after its object locks, so it can meet a lease holder that
    /// waits for one of its tables. It is then the deadlock victim and can be sent again.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: DROP SCHEMA after its table locks can be the victim and is sent again")]
    public async Task ExecuteAsync_DropSchemaMeetsLeaseHolder_ShouldBeVictimAndSucceedOnRetry()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-deadlock-statements", new());
        var database = await engine.CreateDatabaseAsync("dd3", guard.Token);
        await using var dropper = await database.CreateSessionAsync(guard.Token);
        await using var indexer = await database.CreateSessionAsync(guard.Token);
        await Exec(dropper, "CREATE SCHEMA ds", guard.Token);
        await Exec(dropper, "CREATE TABLE ds.t(id INT)", guard.Token);
        using var waits = RecordLockWaits();
        using var locked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        SqlPlanExecutor.SchemaDdlLocked = () => { locked.Set(); release.Wait(guard.Token); };
        Task dropping = DedicatedTestTask.Run(() => Exec(dropper, "DROP SCHEMA ds CASCADE", guard.Token), guard.Token);
        Task? indexing = null;
        try
        {
            locked.Wait(guard.Token);
            SqlPlanExecutor.SchemaDdlLocked = null;
            indexing = Exec(indexer, "CREATE INDEX ix ON ds.t(id)", guard.Token);
            await WaitForLockWaitAsync(waits, "dd3", 1, indexing, guard.Token);

            // Act
            release.Set();
            var victim = await Should.ThrowAsync<DatabaseTransactionDeadlockException>(() => dropping.WaitAsync(guard.Token));
            await indexing.WaitAsync(guard.Token);

            // Assert
            victim.Message.ShouldContain("SQL definitions of database dd3");
            database.Catalog.TryGetTable("ds", "t", out _).ShouldBeTrue();
            await Exec(dropper, "DROP SCHEMA ds CASCADE", guard.Token);
            database.Catalog.TryGetTable("ds", "t", out _).ShouldBeFalse();
        }
        finally
        {
            SqlPlanExecutor.SchemaDdlLocked = null;
            release.Set();
            try { await dropping; } catch { }
            if (indexing is not null) { try { await indexing; } catch { } }
        }
    }

    /// <summary>
    /// A caller that holds object locks and asks for the shared lease goes ahead of a queued
    /// exclusive request that waits for it.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: a holder of object locks does not queue behind a waiter that waits for it")]
    public async Task ExecuteAsync_SequenceDdlBehindWaitingDefinition_ShouldNotQueue()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-fairness", new());
        var database = await engine.CreateDatabaseAsync("df1", guard.Token);
        await using var changer = await database.CreateSessionAsync(guard.Token);
        await using var creator = await database.CreateSessionAsync(guard.Token);
        await using var viewer = await database.CreateSessionAsync(guard.Token);
        await Exec(changer, "CREATE SEQUENCE s", guard.Token);
        using var waits = RecordLockWaits();
        using var locked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var queued = new ConcurrentQueue<LockMode>();
        var exclusiveQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlPlanExecutor.SequenceDdlLocked = () => { locked.Set(); release.Wait(guard.Token); };
        SqlDdlInterlock.DefinitionLeaseQueued = (_, mode) =>
        {
            queued.Enqueue(mode);
            if (mode == LockMode.Exclusive) { exclusiveQueued.TrySetResult(); }
        };
        Task altering = DedicatedTestTask.Run(() => Exec(changer, "ALTER SEQUENCE s CACHE 4", guard.Token), guard.Token);
        Task? creating = null;
        Task? viewing = null;
        try
        {
            locked.Wait(guard.Token);
            SqlPlanExecutor.SequenceDdlLocked = null;
            // The table takes the shared lease, then waits for the sequence the changer holds.
            creating = Exec(creator, "CREATE TABLE x(id INT DEFAULT nextval('s'))", guard.Token);
            await WaitForLockWaitAsync(waits, "df1", 1, creating, guard.Token);
            // The view queues for the exclusive lease behind the table, so it waits for the changer.
            viewing = Exec(viewer, "CREATE VIEW v AS SELECT 1 AS k", guard.Token);
            await exclusiveQueued.Task.WaitAsync(guard.Token);

            // Act
            release.Set();
            await Task.WhenAll(altering, creating, viewing).WaitAsync(guard.Token);

            // Assert
            queued.ShouldBe([LockMode.Exclusive]);
            database.Catalog.FindSequence("dbo", "s").ShouldNotBeNull().Options.Cache.ShouldBe(4);
            database.Catalog.TryGetTable("dbo", "x", out _).ShouldBeTrue();
        }
        finally
        {
            SqlPlanExecutor.SequenceDdlLocked = null;
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            release.Set();
            try { await altering; } catch { }
            if (creating is not null) { try { await creating; } catch { } }
            if (viewing is not null) { try { await viewing; } catch { } }
        }
    }

    /// <summary>
    /// Ordinary statements that arrive while a definition statement waits queue behind it, so a
    /// stream of them cannot starve it.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: later ordinary statements queue behind a waiting definition")]
    public async Task ExecuteAsync_OrdinaryStreamBehindDefinition_ShouldNotStarveIt()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-starvation", new());
        var database = await engine.CreateDatabaseAsync("ds1", guard.Token);
        await using var holder = await database.CreateSessionAsync(guard.Token);
        await using var viewer = await database.CreateSessionAsync(guard.Token);
        var sessions = new List<SqlDatabaseSession>();
        for (int i = 0; i < 5; i++) { sessions.Add(await database.CreateSessionAsync(guard.Token)); }
        using var pause = HoldFirstGrant(guard.Token);
        var granted = new ConcurrentQueue<LockMode>();
        int shared = 0;
        var exclusiveQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (_, mode) =>
        {
            if (mode == LockMode.Exclusive) { exclusiveQueued.TrySetResult(); }
            else { Interlocked.Increment(ref shared); }
        };
        Task first = DedicatedTestTask.Run(() => pause.Run(() => Exec(holder, "CREATE TABLE held(id INT)", guard.Token)), guard.Token);
        var stream = new List<Task>();
        Task? viewing = null;
        try
        {
            pause.Entered.Wait(guard.Token);
            pause.Granted = mode => granted.Enqueue(mode);
            viewing = Exec(viewer, "CREATE VIEW v AS SELECT 1 AS k", guard.Token);
            await exclusiveQueued.Task.WaitAsync(guard.Token);

            // Act
            for (int i = 0; i < sessions.Count; i++)
            {
                stream.Add(Exec(sessions[i], $"CREATE TABLE later{i}(id INT)", guard.Token));
                await WaitUntilAsync(() => Volatile.Read(ref shared) == stream.Count, guard.Token);
            }
            viewing.IsCompleted.ShouldBeFalse();
            pause.Release();
            await Task.WhenAll(stream.Append(first).Append(viewing)).WaitAsync(guard.Token);

            // Assert
            granted.First().ShouldBe(LockMode.Exclusive);
            granted.Count(mode => mode == LockMode.Shared).ShouldBe(sessions.Count);
        }
        finally
        {
            pause.Release();
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            try { await first; } catch { }
            foreach (var task in stream) { try { await task; } catch { } }
            if (viewing is not null) { try { await viewing; } catch { } }
            foreach (var session in sessions) { await session.DisposeAsync(); }
        }
    }

    /// <summary>
    /// A CTAS that waits for the lease reads with a snapshot taken after the grant, so it copies
    /// every row a table committed while it waited.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: a CTAS that waited copies every row committed before its grant")]
    public async Task ExecuteAsync_TableAsAfterWait_ShouldReadWithSnapshotAfterGrant()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-ctas-snapshot", new());
        var database = await engine.CreateDatabaseAsync("dc1", guard.Token);
        await using var copier = await database.CreateSessionAsync(guard.Token);
        await using var viewer = await database.CreateSessionAsync(guard.Token);
        await using var reader = await database.CreateSessionAsync(guard.Token);
        await Exec(copier, "CREATE TABLE src(id INT)", guard.Token);
        await Exec(copier, "INSERT INTO src SELECT x FROM generate_series(1, 200) g(x)", guard.Token);
        using var pause = HoldFirstGrant(guard.Token);
        var queued = new ConcurrentQueue<LockMode>();
        SqlDdlInterlock.DefinitionLeaseQueued = (_, mode) => queued.Enqueue(mode);
        Task first = DedicatedTestTask.Run(() => pause.Run(() => Exec(copier, "CREATE TABLE a AS SELECT id FROM src", guard.Token)), guard.Token);
        Task? viewing = null;
        Task? copying = null;
        try
        {
            pause.Entered.Wait(guard.Token);
            viewing = Exec(viewer, "CREATE VIEW vb AS SELECT 1 AS k", guard.Token);
            await WaitUntilAsync(() => queued.Count == 1, guard.Token);
            copying = Exec(reader, "CREATE TABLE b AS SELECT * FROM a", guard.Token);
            await WaitUntilAsync(() => queued.Count == 2, guard.Token);

            // Act
            pause.Release();
            await Task.WhenAll(first, viewing, copying).WaitAsync(guard.Token);

            // Assert
            queued.ShouldBe([LockMode.Exclusive, LockMode.Shared]);
            (await Scalar(reader, "SELECT COUNT(*) FROM b", guard.Token)).ShouldBe(200L);
            (await Scalar(reader, "SELECT COUNT(*) FROM a", guard.Token)).ShouldBe(200L);
        }
        finally
        {
            pause.Release();
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            try { await first; } catch { }
            if (viewing is not null) { try { await viewing; } catch { } }
            if (copying is not null) { try { await copying; } catch { } }
        }
    }

    /// <summary>
    /// ROLLBACK TO a savepoint gives back the exclusive lease a later replacement took, as it
    /// gives back a table lock taken after the savepoint.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: ROLLBACK TO gives the lease back as it gives back a table lock")]
    public async Task ExecuteAsync_RollbackToSavepoint_ShouldReleaseLeaseLikeTableLock()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-savepoint", new());
        var database = await engine.CreateDatabaseAsync("dp1", guard.Token);
        await using var replacer = await database.CreateSessionAsync(guard.Token);
        await using var viewer = await database.CreateSessionAsync(guard.Token);
        await Exec(replacer, "CREATE TABLE t(id INT PRIMARY KEY)", guard.Token);
        await Exec(replacer, "INSERT INTO t VALUES (1)", guard.Token);
        await Exec(replacer, "CREATE FUNCTION fr(p INT) RETURNS INT RETURN p + 1", guard.Token);
        ulong table = database.Catalog.Tables.Single(value => value.Name == "t").ObjectId;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (_, _) => queued.TrySetResult();
        try
        {
            await using var transaction = await replacer.BeginTransactionAsync(guard.Token);
            await Exec(replacer, "SAVEPOINT before_lock", guard.Token);
            (await Rows(replacer, "SELECT id FROM t FOR SHARE", guard.Token)).Length.ShouldBe(1);
            bool tableHeld = !Probe(database, LockResource.Object(table), LockMode.Exclusive);
            await Exec(replacer, "ROLLBACK TO SAVEPOINT before_lock", guard.Token);
            bool tableReleased = Probe(database, LockResource.Object(table), LockMode.Exclusive);
            await Exec(replacer, "SAVEPOINT before_lease", guard.Token);
            await Exec(replacer, "CREATE OR REPLACE FUNCTION fr(p INT) RETURNS INT RETURN p + 2", guard.Token);
            var viewing = Exec(viewer, "CREATE VIEW v AS SELECT 1 AS k", guard.Token);
            await queued.Task.WaitAsync(guard.Token);
            viewing.IsCompleted.ShouldBeFalse();

            // Act
            await Exec(replacer, "ROLLBACK TO SAVEPOINT before_lease", guard.Token);
            await viewing.WaitAsync(guard.Token);

            // Assert
            tableHeld.ShouldBeTrue();
            tableReleased.ShouldBeTrue();
            transaction.State.ShouldBe(TransactionState.Active);
            await transaction.CommitAsync(guard.Token);
            (await Scalar(replacer, "SELECT fr(1)", guard.Token)).ShouldBe(2L);
            database.Catalog.CaptureSnapshot().Views.ShouldHaveSingleItem().Name.ShouldBe("v");
        }
        finally { SqlDdlInterlock.DefinitionLeaseQueued = null; }
    }

    /// <summary>
    /// An explicit transaction that sends ordinary DDL is refused at once, without a lease wait.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: DDL in an explicit transaction is refused without waiting")]
    public async Task ExecuteAsync_DdlInExplicitTransaction_ShouldRefuseWithoutWaiting()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-explicit", new());
        var database = await engine.CreateDatabaseAsync("de1", guard.Token);
        await using var holder = await database.CreateSessionAsync(guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await Exec(holder, "CREATE TABLE t(id INT)", guard.Token);
        using var pause = HoldFirstGrant(guard.Token);
        int queued = 0;
        SqlDdlInterlock.DefinitionLeaseQueued = (_, _) => queued++;
        Task definition = DedicatedTestTask.Run(() => pause.Run(() => Exec(holder, "CREATE VIEW v AS SELECT id FROM t", guard.Token)), guard.Token);
        try
        {
            pause.Entered.Wait(guard.Token);
            await using var transaction = await session.BeginTransactionAsync(guard.Token);

            // Act
            var result = await session.ExecuteAsync("CREATE TABLE u(id INT)", cancellationToken: guard.Token).AsTask().WaitAsync(guard.Token);

            // Assert
            result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04003");
            queued.ShouldBe(0);
            definition.IsCompleted.ShouldBeFalse();
            await transaction.RollbackAsync(guard.Token);
        }
        finally
        {
            pause.Release();
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            try { await definition; } catch { }
        }
    }

    /// <summary>
    /// COMMIT of a staged replacement is refused under the schema-apply rule while REWRITE TABLE
    /// waits for the lease; the transaction ends and the rewrite then runs.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease: a replacement COMMIT during a waiting rewrite ends the transaction")]
    public async Task CommitAsync_RewriteWaitingForLease_ShouldEndTransactionAndRunRewrite()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("definition-rewrite-commit", new());
        var database = await engine.CreateDatabaseAsync("dr1", guard.Token);
        await using var replacer = await database.CreateSessionAsync(guard.Token);
        await Exec(replacer, "CREATE TABLE rw(gone INT, id INT PRIMARY KEY)", guard.Token);
        await Exec(replacer, "INSERT INTO rw VALUES (9, 1)", guard.Token);
        await Exec(replacer, "ALTER TABLE rw DROP COLUMN gone", guard.Token);
        await Exec(replacer, "CREATE FUNCTION fr(p INT) RETURNS INT RETURN p + 1", guard.Token);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (_, _) => queued.TrySetResult();
        try
        {
            var transaction = await replacer.BeginTransactionAsync(guard.Token);
            await Exec(replacer, "CREATE OR REPLACE FUNCTION fr(p INT) RETURNS INT RETURN p + 2", guard.Token);
            var rewriting = database.RewriteTableAsync(database.Catalog.Tables.Single(value => value.Name == "rw"), guard.Token).AsTask();
            await queued.Task.WaitAsync(guard.Token);

            // Act
            var refusal = await Should.ThrowAsync<DatabaseObjectLockedException>(() => transaction.CommitAsync(guard.Token).AsTask());
            await rewriting.WaitAsync(guard.Token);

            // Assert
            refusal.Message.ShouldContain("APPLY SCHEMA");
            transaction.State.ShouldNotBe(TransactionState.Active);
            (await Scalar(replacer, "SELECT fr(1)", guard.Token)).ShouldBe(2L);
            (await Scalar(replacer, "SELECT id FROM rw", guard.Token)).ShouldBe(1L);
        }
        finally { SqlDdlInterlock.DefinitionLeaseQueued = null; }
    }

    /// <summary>
    /// Several sessions send random definition and table statements at once, and every
    /// statement ends: it runs, fails on its own merits, or is a deadlock victim.
    /// </summary>
    /// <param name="seed">The random seed.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Definition lease: random mixed DDL in several sessions always ends")]
    [InlineData(2319)]
    [InlineData(1878)]
    [InlineData(42)]
    public async Task ExecuteAsync_RandomMixedDdl_ShouldAlwaysEnd(int seed)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var engine = SqlDatabaseEngine.Create("definition-random", new());
        var database = await engine.CreateDatabaseAsync("dm1", guard.Token);
        await using (var setup = await database.CreateSessionAsync(guard.Token))
        {
            await Exec(setup, "CREATE TABLE t(id INT PRIMARY KEY)", guard.Token);
            await Exec(setup, "INSERT INTO t VALUES (1), (2)", guard.Token);
            await Exec(setup, "CREATE SEQUENCE s", guard.Token);
        }
        var outcomes = new ConcurrentDictionary<string, int>();

        // Act
        var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            var random = new Random(seed * 31 + worker);
            await using var session = await database.CreateSessionAsync(guard.Token);
            for (int step = 0; step < 40; step++)
            {
                outcomes.AddOrUpdate(await RunRandomAsync(session, random, guard.Token), 1, (_, count) => count + 1);
            }
        }, guard.Token)).ToArray();
        await Task.WhenAll(workers).WaitAsync(guard.Token);

        // Assert
        outcomes.Keys.ShouldNotContain(key => key.StartsWith("locked", StringComparison.Ordinal));
        outcomes.Values.Sum().ShouldBe(160);
        _output.WriteLine($"DEFINITION_RANDOM|seed={seed}|{string.Join(',', outcomes.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value))}");
    }

    private static async Task<string> RunRandomAsync(SqlDatabaseSession session, Random random, CancellationToken token)
    {
        int n = random.Next(4);
        string sql = random.Next(12) switch
        {
            0 => $"CREATE VIEW rv{n} AS SELECT id FROM t",
            1 => $"DROP VIEW rv{n}",
            2 => $"CREATE TABLE rt{n}(id INT)",
            3 => $"DROP TABLE rt{n}",
            4 => $"CREATE FUNCTION rf{n}(p INT) RETURNS INT RETURN p + {n}",
            5 => $"CREATE SCHEMA rs{n}",
            6 => $"DROP SCHEMA rs{n} CASCADE",
            7 => $"CREATE TABLE rs{n}.inner_t(id INT)",
            8 => "ALTER SEQUENCE s CACHE " + (n + 1),
            9 => $"CREATE TABLE rc{n} AS SELECT id FROM t",
            10 => $"CREATE INDEX ri{n} ON t(id)",
            _ => replacement,
        };
        try
        {
            if (sql == replacement)
            {
                await using var transaction = await session.BeginTransactionAsync(token);
                var staged = await session.ExecuteAsync($"CREATE OR REPLACE FUNCTION rf{n}(p INT) RETURNS INT RETURN p * {n + 2}", cancellationToken: token);
                if (staged.Diagnostics.Count != 0) { return "replace-refused:" + staged.Diagnostics[0].Code; }
                await transaction.CommitAsync(token);
                return "replace-committed";
            }
            var result = await session.ExecuteAsync(sql, cancellationToken: token);
            return result.Diagnostics.Count == 0 ? "ran" : "error:" + result.Diagnostics[0].Code;
        }
        catch (DatabaseObjectLockedException locked) { return "locked:" + locked.Message; }
        catch (DatabaseTransactionDeadlockException) { return "deadlock"; }
        catch (DatabaseException failure) { return "error:" + (failure.Diagnostics?.FirstOrDefault()?.Code ?? failure.GetType().Name); }
    }

    private static async Task RunPairAsync(SqlDatabaseSession holderSession, SqlDatabaseSession waiterSession,
        (string Name, bool Definition, string[] Seed, string Sql) held, int first,
        (string Name, bool Definition, string[] Seed, string Sql) waiting, int second, CancellationToken token)
    {
        foreach (string seed in held.Seed) { await Exec(holderSession, string.Format(seed, first), token); }
        foreach (string seed in waiting.Seed) { await Exec(holderSession, string.Format(seed, second), token); }
        var queued = new TaskCompletionSource<LockMode>(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (_, mode) => queued.TrySetResult(mode);
        using var pause = HoldFirstGrant(token);
        SqlDatabaseTransaction? holderTransaction = null;
        SqlDatabaseTransaction? waiterTransaction = null;
        Task? holding = null;
        Task? waiter = null;
        string pair = held.Name + " then " + waiting.Name;
        try
        {
            if (held.Name == replacement)
            {
                holderTransaction = await holderSession.BeginTransactionAsync(token);
                await Exec(holderSession, string.Format(held.Sql, first), token);
            }
            else
            {
                holding = DedicatedTestTask.Run(() => pause.Run(() => Exec(holderSession, string.Format(held.Sql, first), token)), token);
                // A holder that ends before its grant ran without the lease; fail at once.
                var started = await Task.WhenAny(pause.EnteredTask, holding).WaitAsync(token);
                if (started == holding) { await holding; }
                pause.EnteredTask.IsCompleted.ShouldBeTrue(pair + ": the holder ended without taking the lease");
            }
            if (waiting.Name == replacement)
            {
                waiterTransaction = await waiterSession.BeginTransactionAsync(token);
            }
            waiter = Exec(waiterSession, string.Format(waiting.Sql, second), token);
            // A statement that ends before it queues ran without the lease; fail at once.
            var winner = await Task.WhenAny(queued.Task, waiter).WaitAsync(token);
            if (winner == waiter) { await waiter; }
            queued.Task.IsCompleted.ShouldBeTrue(pair + ": the statement ended without waiting for the lease");
            (await queued.Task).ShouldBe(waiting.Definition ? LockMode.Exclusive : LockMode.Shared, pair);
            waiter.IsCompleted.ShouldBeFalse(pair);
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            if (holderTransaction is not null) { await holderTransaction.CommitAsync(token); }
            else
            {
                pause.Release();
                await holding!.WaitAsync(token);
            }
            await waiter.WaitAsync(token);
            if (waiterTransaction is not null) { await waiterTransaction.CommitAsync(token); }
        }
        catch (Exception failure) when (failure is not ShouldAssertException)
        {
            throw new InvalidOperationException(pair, failure);
        }
        finally
        {
            pause.Release();
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            if (holding is not null) { try { await holding; } catch { } }
            if (waiter is not null) { try { await waiter; } catch { } }
            if (holderTransaction is not null) { await holderTransaction.DisposeAsync(); }
            if (waiterTransaction is not null) { await waiterTransaction.DisposeAsync(); }
        }
    }

    private static bool Probe(SqlDatabase database, LockResource resource, LockMode mode)
    {
        var probe = new TransactionSequence(ulong.MaxValue - 1);
        bool acquired = database.Coordinator.LockManager.TryAcquire(probe, resource, mode);
        database.Coordinator.LockManager.ReleaseAll(probe);
        return acquired;
    }

    private static EventSourceRecorder RecordLockWaits() => new(
        EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);

    private static async Task WaitForLockWaitAsync(EventSourceRecorder events, string database, int count, Task operation,
        CancellationToken token)
    {
        while (events.Events.Count(item => item.EventName == "LockWaitStart" && item.Payload is { Count: > 0 } payload
            && Equals(payload[0], database)) < count)
        {
            if (operation.IsCompleted) { await operation; }
            operation.IsCompleted.ShouldBeFalse("The operation must still be waiting for a lock.");
            await Task.Delay(1, token);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) { await Task.Delay(1, token); }
    }

    private static async Task Exec(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: token);
        result.Diagnostics.ShouldBeEmpty(sql);
    }

    private static async Task<object?[][]> Rows(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(token)) { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return rows.ToArray();
    }

    private static async Task<long> Scalar(SqlDatabaseSession session, string sql, CancellationToken token)
        => Convert.ToInt64((await Rows(session, sql, token)).ShouldHaveSingleItem().ShouldHaveSingleItem(), System.Globalization.CultureInfo.InvariantCulture);

    private static GrantPause HoldFirstGrant(CancellationToken token) => new(token);

    /// <summary>
    /// Holds the first lease grant made in the flow that runs through <see cref="Run"/>.
    /// </summary>
    private sealed class GrantPause : IDisposable
    {
        private readonly AsyncLocal<bool> _flow = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken _token;
        private int _armed = 1;

        internal GrantPause(CancellationToken token)
        {
            _token = token;
            SqlDdlInterlock.DefinitionLeaseGranted = OnGranted;
        }

        internal ManualResetEventSlim Entered { get; } = new();

        internal Task EnteredTask => _entered.Task;

        internal Action<LockMode>? Granted { get; set; }

        internal async Task Run(Func<Task> action)
        {
            _flow.Value = true;
            await action();
        }

        internal void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            SqlDdlInterlock.DefinitionLeaseGranted = null;
            Entered.Dispose();
            _release.Dispose();
        }

        private void OnGranted(LockManager _, LockMode mode)
        {
            if (_flow.Value && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Entered.Set();
                _entered.TrySetResult();
                _release.Wait(_token);
                return;
            }
            Granted?.Invoke(mode);
        }
    }
}
