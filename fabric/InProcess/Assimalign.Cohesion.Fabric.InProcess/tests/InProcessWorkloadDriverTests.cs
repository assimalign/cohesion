using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.InProcess.WorkloadFixture;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Generated.Assimalign.Cohesion.Fabric.InProcess.WorkloadFixture;
using Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Fabric.InProcess.Tests;

public class InProcessWorkloadDriverTests
{
    private const string DisplayPrefix = "Cohesion Test [Fabric.InProcess] - Workload driver: ";
    private const string ProgramName = "Assimalign.Cohesion.Fabric.InProcess.WorkloadFixture";

    [Theory(DisplayName = DisplayPrefix + "Should run the selected entry with the scoped environment and observe shutdown")]
    [InlineData(null, "primary")]
    [InlineData("worker", "worker")]
    public async Task Reconcile_Fixture_ShouldRunAndStopAsync(string? tier, string entry)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var driver = CreateDriver();
        var source = tier is null ? WorkloadSource.FromProgram(ProgramName) : WorkloadSource.FromProgram(ProgramName, tier);
        var workload = CreateWorkload(source);

        try
        {
            // Act
            var initial = await ReconcileAsync(driver, workload, timeout.Token);
            var invocation = await FixtureProgram.ReadInvocationAsync(timeout.Token);
            var running = await ReconcileAsync(driver, workload, timeout.Token);

            // Assert
            initial.Faults.ShouldBeEmpty();
            Status(running).GetProperty("status").GetString().ShouldBe("Running");
            running.State.ShouldBe(ProvisioningState.Succeeded);
            invocation.ShouldBe(new FixtureProgram.Invocation(entry, "inprocess", workload.Resource.Id.Value, tier, "7"));

            var stoppedWorkload = workload with
            {
                Resource = workload.Resource with { Generation = 8 },
                Spec = workload.Spec with { Replicas = 0 },
            };
            var exited = await ObserveUntilAsync(driver, stoppedWorkload, "Exited", timeout.Token);
            exited.Faults.ShouldBeEmpty();
            Status(exited).GetProperty("exitCode").GetInt32().ShouldBe(0);

            // A reconcile for the old desired generation cannot restart the stopped program.
            Status(await ReconcileAsync(driver, workload, timeout.Token)).GetProperty("status").GetString().ShouldBe("Exited");
        }
        finally
        {
            await ReleaseAsync(driver, workload);
        }
    }

    [Fact(DisplayName = DisplayPrefix + "Should classify an entry exception as a crashing workload")]
    public async Task Reconcile_ThrowingTier_ShouldReportCrashAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var driver = CreateDriver();
        var workload = CreateWorkload(WorkloadSource.FromProgram(ProgramName, "fail"));

        try
        {
            // Act
            var failed = await ObserveUntilAsync(driver, workload, "Failed", timeout.Token);

            // Assert
            failed.State.ShouldBe(ProvisioningState.Failed);
            failed.RequeueAfter.ShouldBeNull();
            var fault = failed.Faults.ShouldHaveSingleItem();
            fault.Code.ShouldBe(FaultCode.WorkloadCrashing);
            fault.Disposition.ShouldBe(FaultDisposition.NeedsChange);
            fault.Platform.Reason.ShouldBe(InProcessFaultReasons.EntryPointThrew);
            fault.Platform.Message.ShouldBe("Fixture entry failed.");
            (await ReconcileAsync(driver, workload, timeout.Token)).Faults.ShouldBe([fault]);
        }
        finally
        {
            await ReleaseAsync(driver, workload);
        }
    }

    [Fact(DisplayName = DisplayPrefix + "Should classify an unbound program as invalid configuration")]
    public async Task Reconcile_UnboundProgram_ShouldReportInvalidConfigurationAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var driver = CreateDriver();
        var workload = CreateWorkload(WorkloadSource.FromProgram("UnboundProgram"));

        // Act
        var failed = await ReconcileAsync(driver, workload, timeout.Token);

        // Assert
        failed.State.ShouldBe(ProvisioningState.Failed);
        var fault = failed.Faults.ShouldHaveSingleItem();
        fault.Code.ShouldBe(FaultCode.ConfigInvalid);
        fault.Platform.Reason.ShouldBe(InProcessFaultReasons.ProgramMissing);
    }

    [Fact(DisplayName = DisplayPrefix + "Should preserve an unsuccessful entry's exit code")]
    public async Task Reconcile_UnsuccessfulExit_ShouldReportExitCodeAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var driver = CreateDriver();
        var workload = CreateWorkload(WorkloadSource.FromProgram(ProgramName, "exit"));

        try
        {
            // Act
            var failed = await ObserveUntilAsync(driver, workload, "Failed", timeout.Token);

            // Assert
            Status(failed).GetProperty("exitCode").GetInt32().ShouldBe(23);
            var fault = failed.Faults.ShouldHaveSingleItem();
            fault.Code.ShouldBe(FaultCode.WorkloadCrashing);
            fault.Platform.Reason.ShouldBe(InProcessFaultReasons.EntryPointExited);
        }
        finally
        {
            await ReleaseAsync(driver, workload);
        }
    }

    [Fact(DisplayName = DisplayPrefix + "Should keep a workload stopped when an older start arrives")]
    public async Task Reconcile_StaleStartAfterScaleToZero_ShouldStayStoppedAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var driver = CreateDriver();
        var stale = CreateWorkload(WorkloadSource.FromProgram(ProgramName));
        var workload = stale with
        {
            Resource = stale.Resource with { Generation = 8 },
            Spec = stale.Spec with { Replicas = 0 },
        };

        try
        {
            // Act
            await ReconcileAsync(driver, workload, timeout.Token);
            var observation = await ReconcileAsync(driver, stale, timeout.Token);

            // Assert
            Status(observation).GetProperty("status").GetString().ShouldBe("Stopped");
        }
        finally
        {
            await ReleaseAsync(driver, workload);
        }
    }

    [Fact(DisplayName = DisplayPrefix + "Should replace an older generation and release the running replacement")]
    public async Task Reconcile_NewerGeneration_ShouldReplaceThenReleaseAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var driver = CreateDriver();
        var workload = CreateWorkload(WorkloadSource.FromProgram(ProgramName));
        var replacement = workload with
        {
            Resource = workload.Resource with { Generation = 8 },
            Spec = workload.Spec with { Source = WorkloadSource.FromProgram(ProgramName, "worker") },
        };

        try
        {
            // Act
            await ReconcileAsync(driver, workload, timeout.Token);
            (await FixtureProgram.ReadInvocationAsync(timeout.Token)).Entry.ShouldBe("primary");
            await ObserveUntilAsync(driver, replacement, "Running", timeout.Token);
            var invocation = await FixtureProgram.ReadInvocationAsync(timeout.Token);

            // Assert
            invocation.ShouldBe(new FixtureProgram.Invocation("worker", "inprocess", workload.Resource.Id.Value, "worker", "8"));
        }
        finally
        {
            await ReleaseAsync(driver, replacement);
        }

        (await driver.ReleaseAsync(replacement, timeout.Token)).Released.ShouldBeTrue();
    }

    private static IWorkloadDriver<InProcessWorkloadOptions> CreateDriver()
    {
        var platform = new InProcessPlatform(new Dictionary<string, Func<string?, string[], Task<int>>>
        {
            [ProgramName] = ProgramBridge.RunTierAsync,
        });
        var registration = FabricPlatformRegistration.Create(platform, [WorkloadResourceTypes.Workloads]);
        registration.TryGetDriver(WorkloadResourceTypes.Workloads, out var driver).ShouldBeTrue();
        return driver.ShouldBeAssignableTo<IWorkloadDriver<InProcessWorkloadOptions>>();
    }

    private static WorkloadView<InProcessWorkloadOptions> CreateWorkload(WorkloadSource source)
        => new(
            new ResourceView(new ResourceId("/environments/local/applications/test/providers/Cohesion.Workloads/workloads/fixture"),
                ResourceUid.CreateVersion7(), WorkloadResourceTypes.Workloads, InProcessPlatform.PlatformContractVersion, 7, null, default),
            new WorkloadSpec { Source = source },
            null,
            new FabricEnvironment(new ResourceId("/environments/local"), InProcessPlatform.PlatformName,
                InProcessPlatform.PlatformContractVersion, new FabricEnvironmentPolicy(), new Dictionary<string, string>()));

    private static ValueTask<WorkloadObservation> ReconcileAsync(
        IWorkloadDriver<InProcessWorkloadOptions> driver, WorkloadView<InProcessWorkloadOptions> workload, CancellationToken cancellationToken)
        => driver.ReconcileAsync(workload,
            new FabricOperation(new ResourceId("/environments/local/operations/test"), workload.Resource.Generation, DateTimeOffset.UtcNow),
            cancellationToken);

    private static JsonElement Status(WorkloadObservation observation) => observation.Outputs["platform.inprocess"];

    private static async Task<WorkloadObservation> ObserveUntilAsync(
        IWorkloadDriver<InProcessWorkloadOptions> driver, WorkloadView<InProcessWorkloadOptions> workload, string status, CancellationToken cancellationToken)
    {
        while (true)
        {
            var observation = await ReconcileAsync(driver, workload, cancellationToken);
            if (Status(observation).GetProperty("status").GetString() == status)
            {
                return observation;
            }

            await Task.Delay(observation.RequeueAfter.ShouldNotBeNull(), cancellationToken);
        }
    }

    private static async Task ReleaseAsync(IWorkloadDriver<InProcessWorkloadOptions> driver, WorkloadView<InProcessWorkloadOptions> workload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var result = await driver.ReleaseAsync(workload, timeout.Token);
            if (result.Released)
            {
                return;
            }

            await Task.Delay(result.RequeueAfter.ShouldNotBeNull(), timeout.Token);
        }
    }
}
