using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

internal sealed class HealthDatabase : DatabaseInstance
{
    internal HealthDatabase(DatabaseEngine engine) : base("paused", engine) { }

    internal void ReportMaintenanceFailure() => SetProvisioningProgress(new DatabaseProvisioningProgress("RewriteTable", "items", 1, 1,
        false, failureCode: "TEST001", detail: "Could not rewrite items"));

    internal void Provision(bool failed) => SetProvisioningProgress(new DatabaseProvisioningProgress(
        "RewriteTable", "items", 1, 1, isRunning: !failed, failureCode: failed ? "TEST002" : null));

    protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    protected override void DisposeCore() { }

    protected override ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
}
