using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Alternate UNIQUE trees serialize concurrent duplicate inserts by logical key")]
    public async Task ExecuteAsync_AlternateUniqueConcurrentDuplicates_ShouldExerciseConflictsAndKeepOneRowPerKey()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var engine = await Builder(new CrashCaptureSqlStorageStrategy()).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token,
            "CREATE TABLE rewrite (v BIGINT NOT NULL)", "CREATE TABLE items (v INT, w INT)",
            "CREATE UNIQUE INDEX uq ON items(v)");
        var registration = database.IndexManager.ExportRegistrations().Single();
        database.IndexManager.PageOwner(registration).ShouldNotBe(Table(database).ObjectId);
        int successes = 0, conflicts = 0, rounds = 0, waits = 0;
        using var listener = new LockWaitListener(database.Name);
        listener.Observed = value => { if (value.EventName == "LockWaitStart") { Interlocked.Increment(ref waits); } };
        var elapsed = Stopwatch.StartNew();

        // Act: minimum exercise interval, then counter completion, bounded by guard.
        do
        {
            int key = ++rounds;
            int arrivals = 0;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var writer = await database.CreateSessionAsync(guard.Token);
                if (Interlocked.Increment(ref arrivals) == 4) { ready.TrySetResult(); }
                await start.Task.WaitAsync(guard.Token);
                try
                {
                    await writer.ExecuteAsync($"INSERT INTO items VALUES({key},1)", cancellationToken: guard.Token);
                    Interlocked.Increment(ref successes);
                }
                catch (DatabaseException failure) when (failure.Diagnostics.Any(diagnostic => diagnostic.Code == "CS03037"))
                { Interlocked.Increment(ref conflicts); }
            }, guard.Token)).ToArray();
            await ready.Task.WaitAsync(guard.Token);
            start.TrySetResult();
            await Task.WhenAll(tasks);
        } while (elapsed.Elapsed < TimeSpan.FromMilliseconds(150) || successes < 8 || conflicts < 24 || Volatile.Read(ref waits) < 8);

        // Assert
        successes.ShouldBe(rounds);
        conflicts.ShouldBe(3 * rounds);
        successes.ShouldBeGreaterThanOrEqualTo(8);
        conflicts.ShouldBeGreaterThanOrEqualTo(24);
        waits.ShouldBeGreaterThanOrEqualTo(8);
        await using var reader = await database.CreateSessionAsync(guard.Token);
        (await RowsAsync(reader, "SELECT COUNT(*) FROM items", guard.Token)).Single()[0].ShouldBe((long)rounds);
        _output.WriteLine($"Alternate UNIQUE stress: rounds={rounds}; successes={successes}; conflicts={conflicts}; waits={waits}");
    }
}
