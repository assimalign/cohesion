using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class ReclamationWait
{
    internal static async Task WaitDoneAsync(SqlDatabase database, IEnumerable<ulong> owners, CancellationToken cancellationToken)
    {
        var purge = database.Engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
        // Discovery can look idle before it publishes a fence. Check the retired owners
        // directly, include their catalog intents and let the last purge visit finish.
        while (database.Catalog.CaptureTableReclamations().Length != 0 ||
            owners.Any(owner => database.DataStorage.GetOwnerPageCount(owner) != 0 ||
                database.DataStorage.GetOwnerIndexPageCount(owner) != 0 || SqlTestCatalog.HasIntent(database, owner)) ||
            !purge.WaitForLanes(TimeSpan.Zero))
        { await Task.Delay(5, cancellationToken); }
        database.OfflineError.ShouldBeNull();
    }

    internal static async Task DrainReclamationAsync(SqlDatabase database, CancellationToken token, Action? afterRunningRead = null)
    {
        database.TableReclamation.Request();
        // Discovery can consume the request between reads. A retired owner
        // stays in the catalog until the worker removes its intent after the final free.
        while (database.TableReclamation.SampleWork(afterRunningRead) || database.Catalog.GetPendingTableReclamations().Count != 0)
        {
            token.ThrowIfCancellationRequested();
            database.TableReclamation.RunBatch(token);
            await Task.Yield();
        }
    }

    internal static async Task ReadSurvivingTreeAsync(SqlDatabase database, BTreeIndexRegistration registration, int count, CancellationToken token)
    {
        database.IndexManager.TryGetIndex(registration.ObjectId, registration.Definition.Name, out var tree).ShouldBeTrue();
        var pin = await database.Coordinator.BeginSnapshotPinAsync(token);
        try
        {
            await using var cursor = tree.OpenCursor(pin.Snapshot, IndexKeyRange.All, cancellationToken: token);
            int read = 0;
            while (await cursor.MoveNextAsync(token)) { read++; }
            read.ShouldBe(count);
        }
        finally { await database.Coordinator.RollbackAsync(pin, token); }
    }
}
