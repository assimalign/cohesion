using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection("SQL namespace DDL interlock")]
public sealed class SqlSchemaDdlInterlockTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - CREATE TABLE and DROP SCHEMA wait for each other in both directions")]
    public async Task ExecuteAsync_ConcurrentSchemaAndTableDdl_ShouldWaitForEachOther()
    {
        // Arrange: pause the first catalog write, including the CREATE TABLE reservation.
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("namespace-interlock", new() { StorageStrategy = storage });
        var database = await engine.CreateDatabaseAsync("nsdb", CancellationToken.None);
        await using var first = await database.CreateSessionAsync(CancellationToken.None);
        await using var second = await database.CreateSessionAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // The event source exists from the first transaction of the process on.
        await first.ExecuteAsync("CREATE SCHEMA warmup", cancellationToken: timeout.Token);
        using var recorder = new EventSourceRecorder(EventSource.GetSources().Single(value =>
            value.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
        var watch = Stopwatch.StartNew();
        int tableFirst = 0;
        int schemaFirst = 0;
        int iteration = 0;

        // Act: continue beyond the minimum until both interleavings have been exercised.
        while ((watch.Elapsed < TimeSpan.FromMilliseconds(100) || tableFirst < 3 || schemaFirst < 3) && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            string name = "ns" + iteration++;
            await first.ExecuteAsync("CREATE SCHEMA " + name, cancellationToken: timeout.Token);
            (await ExerciseAsync("CREATE TABLE " + name + ".t(id INT)", "DROP SCHEMA " + name + " CASCADE")).ShouldBeNull();
            tableFirst++;
            await first.ExecuteAsync("CREATE SCHEMA " + name, cancellationToken: timeout.Token);
            var late = await ExerciseAsync("DROP SCHEMA " + name + " CASCADE", "CREATE TABLE " + name + ".r(id INT)");
            late.ShouldNotBeNull().Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS01028");
            schemaFirst++;
            database.Catalog.Tables.Count.ShouldBe(0);
        }

        // Assert
        tableFirst.ShouldBeGreaterThanOrEqualTo(3);
        schemaFirst.ShouldBeGreaterThanOrEqualTo(3);

        async Task<DatabaseException?> ExerciseAsync(string leading, string waiting)
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var leadingFlow = new AsyncLocal<bool>();
            int armed = 1;
            storage.WriteStarting = () =>
            {
                if (leadingFlow.Value && Interlocked.Exchange(ref armed, 0) == 1)
                {
                    entered.Set();
                    release.Wait(timeout.Token);
                }
            };
            var pending = DedicatedTestTask.Run(async () =>
            {
                leadingFlow.Value = true;
                return await first.ExecuteAsync(leading, cancellationToken: timeout.Token);
            }, timeout.Token);
            Task<DatabaseResult>? late = null;
            try
            {
                entered.Wait(timeout.Token);
                int waits = recorder.Events.Count(IsWait);
                late = second.ExecuteAsync(waiting, cancellationToken: timeout.Token).AsTask();
                while (recorder.Events.Count(IsWait) == waits)
                {
                    late.IsCompleted.ShouldBeFalse();
                    await Task.Yield();
                }
                late.IsCompleted.ShouldBeFalse();
                storage.WriteStarting = null;
                release.Set();
                (await pending.WaitAsync(timeout.Token)).Status.ShouldBe(DatabaseResultStatus.Success);
                try
                {
                    (await late.WaitAsync(timeout.Token)).Status.ShouldBe(DatabaseResultStatus.Success);
                    return null;
                }
                catch (DatabaseException failure)
                {
                    failure.ShouldNotBeOfType<DatabaseObjectLockedException>();
                    return failure;
                }
            }
            finally
            {
                storage.WriteStarting = null;
                release.Set();
                try { await pending; } catch { }
                if (late is not null) { try { await late; } catch { } }
            }
        }

        static bool IsWait(EventWrittenEventArgs value)
        {
            return value.EventName == "LockWaitStart" && value.Payload is { Count: > 0 } payload && Equals(payload[0], "nsdb");
        }
    }
}
