using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

// The same script runs in two catalogs so even table and constraint names agree.
// Only the marked key declaration differs. Readers can hold independent snapshots.
internal sealed class SqlTablePair : IAsyncDisposable
{
    private readonly SqlDatabaseEngine _engine;
    private readonly SqlDatabaseSession[] _writers;
    private readonly SqlDatabaseSession[] _readers;

    private SqlTablePair(SqlDatabaseEngine engine, SqlDatabaseSession[] writers, SqlDatabaseSession[] readers)
    {
        _engine = engine;
        _writers = writers;
        _readers = readers;
    }

    internal static async Task<SqlTablePair> CreateAsync(long? budget = null)
    {
        var options = new SqlDatabaseEngineOptions();
        if (budget.HasValue) { options.StatementMemoryBudget = budget.Value; }
        var engine = SqlDatabaseEngine.Create("pairs", options);
        var heap = await engine.CreateDatabaseAsync("records");
        var tree = await engine.CreateDatabaseAsync("leaves");
        return new SqlTablePair(engine, [await heap.CreateSessionAsync(), await tree.CreateSessionAsync()],
            [await heap.CreateSessionAsync(), await tree.CreateSessionAsync()]);
    }

    internal async Task RewriteAsync(string table)
    {
        foreach (var session in _writers)
        {
            await session.Database.RewriteTableAsync("dbo", table, CancellationToken.None);
        }
    }

    // Compare an ordered INSERT into an empty main tree with converting the same
    // populated record pages. Both scans should return identical values and ties.
    internal async Task ClusterAsync(string keys, string unique)
    {
        string create = $"CREATE {unique}CLUSTERED INDEX main ON t ({keys})";
        await Execute(_writers[0], create);
        await Execute(_writers[0], $"INSERT INTO t SELECT * FROM src ORDER BY {keys},id");
        await Execute(_writers[1], "INSERT INTO t SELECT * FROM src ORDER BY id");
        await Execute(_writers[1], create);
        await CompareAsync("SELECT * FROM t");
    }

    internal async Task RunAsync(string sql, string? code = null, bool reader = false)
    {
        var sessions = reader ? _readers : _writers;
        string? expected = null;
        for (int i = 0; i < sessions.Length; i++)
        {
            string text = sql.Replace("{storage}", i == 0 ? "NONCLUSTERED" : "CLUSTERED", StringComparison.Ordinal);
            if (code is null) { await Execute(sessions[i], text); }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(() => Execute(sessions[i], text));
                error.Diagnostics.ShouldContain(item => item.Code == code);
                if (i == 0) { expected = error.Message; }
                else { error.Message.ShouldBe(expected); }
            }
        }
    }

    // Catch a lost clustering modifier even if both sets of rows would still agree.
    internal async Task CheckStorageAsync(string table)
    {
        string sql = $"SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES WHERE TABLE_NAME='{table}' AND IS_CLUSTERED='YES'";
        (await Rows(_writers[0], sql)).ShouldBeEmpty();
        (await Rows(_writers[1], sql)).ShouldNotBeEmpty();
    }

    internal async Task CheckLiveNumbersAsync(string tableName, int count)
    {
        var db = _writers[1].Database;
        var table = db.Catalog.Tables.Single(table => table.Name == tableName);
        HashSet<ulong>? expected = null;
        foreach (var index in db.Catalog.GetIndexes(table.ObjectId))
        {
            db.IndexManager.TryGetIndex(table.ObjectId, index.Name, out var tree).ShouldBeTrue();
            var rows = new HashSet<ulong>();
            await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
            while (await cursor.MoveNextAsync())
            {
                if (cursor.CurrentDeleter != TransactionSequence.None) { continue; }
                cursor.CurrentEntryReference.ShouldBeInRange(1UL, (ulong)long.MaxValue);
                rows.Add(cursor.CurrentEntryReference).ShouldBeTrue();
            }
            rows.Count.ShouldBe(count);
            expected ??= rows;
            expected.SetEquals(rows).ShouldBeTrue();
        }
        expected.ShouldNotBeNull();
    }

    internal async Task CompareAsync(string query, bool reader = false)
    {
        var sessions = reader ? _readers : _writers;
        var expected = await Rows(sessions[0], query);
        var actual = await Rows(sessions[1], query);
        actual.Length.ShouldBe(expected.Length, query);
        for (int i = 0; i < expected.Length; i++)
        {
            actual[i].Length.ShouldBe(expected[i].Length, query);
            for (int j = 0; j < expected[i].Length; j++)
            {
                object? value = expected[i][j];
                actual[i][j]?.GetType().ShouldBe(value?.GetType(), query);
                actual[i][j].ShouldBe(value, query);
                if (value is DateTimeOffset time) { ((DateTimeOffset)actual[i][j]!).EqualsExact(time).ShouldBeTrue(); }
                if (value is decimal number) { decimal.GetBits((decimal)actual[i][j]!).ShouldBe(decimal.GetBits(number)); }
            }
        }
    }

    internal (long Records, long Leaves) ReadPeakMemory()
        => (_writers[0].LastStatementMetrics!.PeakHashMemoryBytes, _writers[1].LastStatementMetrics!.PeakHashMemoryBytes);

    internal async Task ChangeAsync(string sql)
    {
        var first = await _writers[0].ExecuteAsync(sql);
        var second = await _writers[1].ExecuteAsync(sql);
        first.Status.ShouldBe(DatabaseResultStatus.Success);
        second.Status.ShouldBe(first.Status, sql);
        second.AffectedCount.ShouldBe(first.AffectedCount, sql);
    }

    internal async Task RaceAsync(string first, string second, bool commit, IsolationLevel? level, CancellationToken token,
        bool sameParentKey = false, bool mergeRestart = false, bool newTarget = false)
    {
        string context = $"{first} / {second} / {level} / commit {commit}";
        var records = await Run(0);
        var leaves = await Run(1);
        leaves.Wait.ShouldBe(records.Wait, context);
        if (second.Contains("ON CONFLICT", StringComparison.Ordinal)) { leaves.Wait.ShouldBe("key/Exclusive", context); }
        if (second.StartsWith("UPDATE t", StringComparison.Ordinal)) { leaves.Wait.ShouldBe("row/Exclusive", context); }
        if (second.EndsWith("NOWAIT", StringComparison.Ordinal) || second.EndsWith("SKIP LOCKED", StringComparison.Ordinal))
        { leaves.Wait.ShouldBeEmpty(context); }
        if (newTarget)
        {
            // A record chain ends at DELETE. The clustered restart re-evaluates
            // the source against a different row with the same unique key.
            bool delete = second.Contains("THEN DELETE", StringComparison.Ordinal);
            bool returning = second.Contains("RETURNING", StringComparison.Ordinal);
            records.Result.ShouldBe(returning ? "0/" : "0", context);
            leaves.Result.ShouldBe(delete ? "1/1" : returning ? "1/10" : "1", context);
            records.Repeats.ShouldBe(0, context);
            leaves.Repeats.ShouldBe(1, context);
            (await Rows(_writers[0], "SELECT n FROM t WHERE a=2")).Single()[0].ShouldBe(9);
            var current = await Rows(_writers[1], "SELECT n FROM t WHERE a=2");
            if (delete) { current.ShouldBeEmpty(); }
            else { current.Single()[0].ShouldBe(10); }
            return;
        }
        if (sameParentKey && commit)
        {
            leaves.Result.ShouldBe("1", context);
            leaves.Repeats.ShouldBe(0, context);
            if (level == IsolationLevel.Snapshot) { records.Result.ShouldBe("CS04005", context); }
        }
        else
        {
            leaves.Result.ShouldBe(records.Result, context);
            if (mergeRestart && commit && level != IsolationLevel.Snapshot)
            { leaves.Repeats.ShouldBe(1, context); }
            else { leaves.Repeats.ShouldBe(records.Repeats, context); }
        }

        async Task<(string Wait, string Result, int Repeats)> Run(int i)
        {
            var writer = _writers[i];
            var reader = _readers[i];
            await using var holder = await writer.BeginTransactionAsync(token);
            foreach (string sql in first.Split(';')) { await Execute(writer, sql); }
            await using var contender = level.HasValue ? await reader.BeginTransactionAsync(level.Value, token) : null;
            var queued = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var waits = new LockWaitListener(writer.Database.Name);
            waits.Observed = item =>
            {
                if (item.EventName != "LockWaitStart") { return; }
                var resource = (string)item.Payload![2]!;
                // The event hides the entry number. Its synchronous dispatch still
                // identifies a wait inside sorted unique-key acquisition. Checking
                // the actual caller catches an upsert that waits for the row first.
                string kind = resource.StartsWith("Object:", StringComparison.Ordinal) ? "table" : "row";
                if (kind == "row")
                {
                    // Older continuations can belong to a previous statement.
                    foreach (var frame in new System.Diagnostics.StackTrace().ToString().Split('\n'))
                    {
                        if (!frame.Contains("SqlPlanExecutor.", StringComparison.Ordinal) ||
                            frame.Contains("AcquirePreparationLockAsync", StringComparison.Ordinal)) { continue; }
                        if (frame.Contains("AcquireUniqueKeyLocksAsync", StringComparison.Ordinal)) { kind = "key"; }
                        break;
                    }
                }
                queued.TrySetResult(kind + "/" + item.Payload[3]);
            };
            var pending = reader.ExecuteAsync(second, cancellationToken: token).AsTask();
            var completed = await Task.WhenAny(queued.Task, pending).WaitAsync(token);
            string wait = completed == queued.Task ? await queued.Task : "";
            if (commit) { await holder.CommitAsync(token); }
            else { await holder.RollbackAsync(token); }
            string outcome;
            try
            {
                var result = await pending;
                outcome = result.AffectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (result is DatabaseResultSet rows)
                {
                    await using (rows)
                    {
                        var values = new List<string>();
                        await foreach (var row in rows.GetRowsAsync(token))
                        { values.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
                        outcome += "/" + string.Join(";", values);
                    }
                }
                if (contender is not null) { await contender.CommitAsync(token); }
            }
            catch (DatabaseException error)
            {
                outcome = error.Diagnostics.First().Code!;
                if (contender is not null && contender.Context.State == TransactionState.Active)
                { await contender.RollbackAsync(token); }
            }
            return (wait, outcome, reader.LastRepeats);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var reader in _readers) { await reader.DisposeAsync(); }
        foreach (var writer in _writers) { await writer.DisposeAsync(); }
        await _engine.DisposeAsync();
    }
}
