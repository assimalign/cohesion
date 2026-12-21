using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Web.Health;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed partial class DatabaseHostingEventSourceTests
{
    private static readonly string[] _healthPayload = ["hostId", "engineName", "database", "reason", "cause", "operation", "objectName", "position", "stepCount", "rowsProcessed", "totalRows", "failureCode", "detail"];

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "set_BeforeProvisioning")]
    private static extern void SetFailedOpenHook(SqlDatabaseEngine engine, Action<SqlDatabase>? action);

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Failed-open observation writes the existing transition events once (#1790)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Health_FailedOpenThenCleared_ShouldReportExistingTransitions(int clearing)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.CreateBuilder("failed-open-trace").Build();
        await (await engine.CreateDatabaseAsync("stored", guard.Token)).DisposeAsync();
        var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions { ReopenOfflineDatabases = false });
        builder.AddEngine(engine);
        await using var application = builder.Build(guard.Token);
        SetFailedOpenHook(engine, _ => throw new IOException("SECRET-sentinel"));
        await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("stored", guard.Token));
        using var recorder = new HostingEventRecorder(EventLevel.Informational);

        // Act
        await application.Context.CheckAsync(guard.Token);
        await application.Context.CheckAsync(guard.Token);
        SetFailedOpenHook(engine, null);
        if (clearing == 0) { await engine.OpenDatabaseAsync("stored", guard.Token); }
        if (clearing == 1) { await engine.DropDatabaseAsync("stored", guard.Token); }
        if (clearing == 2)
        {
            SetFailedOpenHook(engine, _ => throw new DatabaseNotFoundException("stored", [new Types.Diagnostic { Code = "CK03002", Severity = Types.DiagnosticSeverity.Error }], null));
            await Should.ThrowAsync<DatabaseNotFoundException>(async () => await engine.OpenDatabaseAsync("stored", guard.Token));
        }
        if (clearing == 3) { await engine.DisposeAsync(); }
        await application.Context.CheckAsync(guard.Token);
        await application.Context.CheckAsync(guard.Token);

        // Assert
        var degraded = Event(recorder, 14, "HealthDegraded", _healthPayload);
        var restored = Event(recorder, 15, "HealthRestored", _healthPayload);
        degraded.Payload![1].ShouldBe(engine.Name);
        degraded.Payload[2].ShouldBe("stored");
        degraded.Payload[3].ShouldBe("Open failed");
        restored.Payload!.Skip(1).ShouldBe(degraded.Payload.Skip(1));
        recorder.Events.ShouldNotContain(value => value.EventId == 0);
        recorder.Events.SelectMany(value => value.Payload ?? []).OfType<string>().Any(text => text.Contains("SECRET", StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Health tracing: offline and reopened database report once")]
    public async Task Health_OfflineReopen_ShouldRestoreOnce()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        FailTwice? worker = null;
        var builder = SqlDatabaseEngine.CreateBuilder("health-offline");
        builder.Options.WorkerFailureWindow = TimeSpan.FromTicks(1);
        builder.Options.WorkerFailureMinimumPasses = 2;
        builder.AddWorker(_ => worker = new FailTwice("health-offline/probe"));
        await using var engine = builder.Build();
        await engine.CreateDatabaseAsync(appValue, timeout.Token);
        var appBuilder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions { ReopenOfflineDatabases = false });
        appBuilder.AddEngine(engine);
        await using var app = appBuilder.Build();
        using var recorder = new HostingEventRecorder(EventLevel.Informational);

        // Act
        worker.ShouldNotBeNull().RunFailingPasses();
        while (engine.OfflineDatabases.Count == 0) { await Task.Delay(1, timeout.Token); }
        for (int poll = 0; poll < 3; poll++) { (await app.Context.CheckAsync(timeout.Token)).Status.ShouldBe(HealthStatus.Unhealthy); }
        await engine.OpenDatabaseAsync(appValue, timeout.Token);
        for (int poll = 0; poll < 3; poll++) { (await app.Context.CheckAsync(timeout.Token)).Status.ShouldBe(HealthStatus.Healthy); }

        // Assert
        Event(recorder, 14, "HealthDegraded", _healthPayload).Payload![4].ShouldBe("CheckpointFailures");
        Event(recorder, 15, "HealthRestored", _healthPayload).Payload![4].ShouldBe("CheckpointFailures");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Health tracing: disabled real health retains the core allocation baseline")]
    public async Task CheckAsync_Disabled_ShouldMatchCoreAllocations()
    {
        // Arrange
        DatabaseHostingEventSource.Log.IsEnabled().ShouldBeFalse();
        await using var engine = SqlDatabaseEngine.Create("health-allocation", new SqlDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("healthy", CancellationToken.None);
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var app = builder.Build();
        for (int warm = 0; warm < 100; warm++) { Measure(false); Measure(true); }

        // Act
        long measured = long.MaxValue;
        long baseline = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            measured = Math.Min(measured, Measure(false));
            baseline = Math.Min(baseline, Measure(true));
        }

        // Assert
        (measured - baseline).ShouldBe(0);

        long Measure(bool core)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < 100; index++)
            {
                var check = core ? app.Context.CheckCoreAsync(CancellationToken.None) : app.Context.CheckAsync(CancellationToken.None);
                check.IsCompletedSuccessfully.ShouldBeTrue();
                check.GetAwaiter().GetResult().Status.ShouldBe(HealthStatus.Healthy);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}
