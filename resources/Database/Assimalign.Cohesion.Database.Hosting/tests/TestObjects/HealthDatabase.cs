using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

internal sealed class HealthDatabase : DatabaseInstance
{
    internal HealthDatabase(DatabaseEngine engine) : base("paused", engine) { }

    internal void HoldSchema() => SetProvisioningProgress(new DatabaseProvisioningProgress("SchemaHeld", "items", 1, 1,
        false, failureCode: "CS03105", detail: "DropColumn 'items.Added' refused"));

    internal void Provision(bool failed) => SetProvisioningProgress(new DatabaseProvisioningProgress(
        "Joint/AddConstraint", "items", 1, 1, isRunning: !failed, failureCode: failed ? "CS03402" : null));

    protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    protected override void DisposeCore() { }

    protected override ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
}
