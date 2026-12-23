using System;
using System.Linq;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref SemaphoreSlim AdmissionSemaphore(TransactionCheckpointInterlock interlock);

    [Fact(DisplayName = "Cohesion Test [Sql] - A full reclamation batch waits outside statement admission (#1283)")]
    public async Task RunBatch_DurabilityFlush_ShouldLeaveStatementAdmissionFree()
    {
        // Arrange: inspect the real semaphore during the journal's synchronous fsync.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = Builder(storage);
        builder.Options.CheckpointJournalSize = 0;
        builder.Options.CheckpointInterval = TimeSpan.FromDays(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        // Only a full batch waits. Each row occupies its own page.
        await session.ExecuteAsync("CREATE TABLE items(v VARCHAR(5000))", cancellationToken: guard.Token);
        SeedRaw(database, [new string('x', 4200)], SqlTableReclamation.BatchSize);
        database.DataStorage.GetOwnerPages(Table(database).ObjectId).Count.ShouldBe(SqlTableReclamation.BatchSize);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            int batchThread = 0, observations = 0, admissions = 0;
            database.TableReclamation.BeforeBatchCommit = (_, _) => batchThread = Environment.CurrentManagedThreadId;
            database.TableReclamation.AfterBatch = (_, _) => batchThread = 0;
            storage.DurableChanged = () =>
            {
                if (batchThread != Environment.CurrentManagedThreadId) { return; }
                Interlocked.Increment(ref observations);
                if (AdmissionSemaphore(TransactionCheckpointInterlock.ForStorage(database.DataStorage)).CurrentCount == 1)
                { Interlocked.Increment(ref admissions); }
            };
            try
            {
                // Act
                await session.ExecuteAsync("DROP TABLE items", cancellationToken: guard.Token);
                database.TableReclamation.RunBatch(guard.Token);
                // Assert: every data durability observation between commit and AfterBatch
                // sees a free admission permit; no duration decides the result.
                observations.ShouldBeGreaterThan(0);
                admissions.ShouldBe(observations);
            }
            finally
            {
                storage.DurableChanged = null;
                database.TableReclamation.BeforeBatchCommit = null;
                database.TableReclamation.AfterBatch = null;
            }
        });
    }
}
