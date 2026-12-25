using System;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

// A synchronous allocation probe must not queue behind a leaf visit.
internal sealed class SqlIndexMaintenanceHold : IDisposable
{
    private readonly SqlIndexMaintenanceWorker _worker;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal SqlIndexMaintenanceHold(SqlDatabaseEngine engine)
    {
        _worker = engine.Workers.OfType<SqlIndexMaintenanceWorker>().Single();
        _worker.BeforeDatabase = _ => _released.Task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _worker.BeforeDatabase = null;
        _released.TrySetResult();
    }
}
