using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class ReclamationWait
{
    internal static async Task WaitDoneAsync(SqlDatabase database, IEnumerable<ulong> owners, CancellationToken cancellationToken)
    {
        var purge = database.Engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
        // Discovery can look idle before it publishes a fence. Check the retired owners
        // directly, include separate catalog intents and let the last purge visit finish.
        while (database.Catalog.CaptureTableReclamations().Length != 0 ||
            owners.Any(owner => database.DataStorage.HasOwnerPages(owner) ||
                database.DataStorage.GetOwnerIndexPageCount(owner) != 0 || database.CatalogStorage.HasOwnerPages(owner)) ||
            !purge.WaitForLanes(TimeSpan.Zero))
        { await Task.Delay(5, cancellationToken); }
        database.OfflineError.ShouldBeNull();
    }
}
