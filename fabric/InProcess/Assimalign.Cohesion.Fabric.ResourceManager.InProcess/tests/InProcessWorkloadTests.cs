using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests;

/// <summary>
/// Verifies in-process workload configuration, readiness and shutdown.
/// </summary>
public sealed class InProcessWorkloadTests
{
    [Fact(DisplayName = TestResources.DisplayPrefix + "Workload: Should diagnose missing properties and allow repeated release")]
    public async Task ReconcileAsync_WithoutProperties_ShouldReportPropertiesMissingAndAllowRelease()
    {
        await using var platform = Create((_, _) => Task.FromResult(0));
        var provider = TestResources.Workloads(platform);
        var resource = TestResources.Workload();
        resource.Properties = null;
        var context = TestResources.Context(resource);

        var result = await provider.ReconcileAsync(context);

        result.State.ShouldBe(ProviderResourceReconcileState.Failed);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("PropertiesMissing");
        diagnostic.Path.ShouldBe("properties");
        (await provider.ReleaseAsync(context)).ShouldBeTrue();
        (await provider.ReleaseAsync(context)).ShouldBeTrue();
    }

    private static readonly TimeSpan _testTimeout = TimeSpan.FromSeconds(10);

    [Theory(DisplayName = TestResources.DisplayPrefix + "Reconcile: Should pass the runtime variables and retain the same program for the same plan")]
    [InlineData(null)]
    [InlineData("example.com/worker:1")]
    public async Task Reconcile_SamePlan_ShouldPassVariablesAndRunOnce(string? image)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var started = new TaskCompletionSource<Invocation>(TaskCreationOptions.RunContinuationsAsynchronously);
            int starts = 0;
            await using var platform = new InProcessPlatform(Programs(async (tier, args) =>
            {
                Interlocked.Increment(ref starts);
                using var listener = Listen("http");
                started.TrySetResult(new Invocation(tier, args,
                    AppEnvironment.GetValue(AppEnvironment.Variables.Application),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Resource),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Platform),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Tier),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Endpoint("http", "HOST")),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Endpoint("http", "SCHEME")),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Configuration("Literal:Key")),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Configuration("Recorded:Key")),
                    AppEnvironment.GetValue(AppEnvironment.Variables.Mount("data")),
                    ((IPEndPoint)listener.LocalEndpoint).Port));
                await UntilShutdownAsync();
                return 0;
            }), root.FullName);

            var volume = new VolumeResource("data");
            var volumes = platform.Providers.Single(provider => provider.Category == ResourceCategory.StorageVolume);
            var volumeResult = await volumes.ReconcileAsync(TestResources.Context(volume));
            string directory = Path.Combine(root.FullName, volumeResult.Outputs["name"]);
            var workload = TestResources.Workload();
            workload.Properties!.Program!.Image = image;
            workload.Properties!.Tier = "worker-tier";
            workload.Properties!.Stateful = true;
            workload.Properties!.Ports.Add(new WorkloadPort("http", 8080));
            workload.Properties!.Mounts.Add(new WorkloadMount(volume.Id, "/data"));
            var reference = new ResourceOutputReference(new ResourceAddress(TestResources.Application, volume.Id), "name");
            workload.Properties!.Settings.Add("Literal:Key", new ResourceValue<string>.Literal("literal"));
            workload.Properties!.Settings.Add("Recorded:Key", new ResourceValue<string>.Output(reference));
            var context = TestResources.Context(workload, new Dictionary<ResourceOutputReference, string> { [reference] = "recorded" });
            var provider = TestResources.Workloads(platform);

            (await provider.ReconcileAsync(context)).State.ShouldBe(ProviderResourceReconcileState.Pending);
            var actual = await started.Task.WaitAsync(_testTimeout);
            var ready = await WaitForAsync(provider, context, ProviderResourceReconcileState.Ready);
            actual.ShouldBe(new Invocation("worker-tier", actual.Args, "test-app", context.Address.Value, "inprocess",
                "worker-tier", "127.0.0.1", "http", "literal", "recorded", directory, actual.Port));
            actual.Args.ShouldBeEmpty();
            ready.Outputs["port.http"].ShouldBe(actual.Port.ToString(CultureInfo.InvariantCulture));
            ready.Outputs["url"].ShouldBe($"http://127.0.0.1:{actual.Port}");

            workload.Metadata["owner"] = "another-owner";
            workload.Properties!.Replicas = 2;
            workload.Properties!.Ports[0] = new WorkloadPort("http", 9090);
            var same = await provider.ReconcileAsync(context);
            same.State.ShouldBe(ProviderResourceReconcileState.Ready);
            same.Outputs["url"].ShouldBe(ready.Outputs["url"]);
            same.Diagnostics.ShouldHaveSingleItem().Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
            Volatile.Read(ref starts).ShouldBe(1);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = TestResources.DisplayPrefix + "Reconcile: Should drain the old task before starting the changed plan")]
    public async Task Reconcile_ChangedPlan_ShouldDrainBeforeStartingReplacement()
    {
        var started = Signal();
        var stopping = Signal();
        var allowExit = Signal();
        var replacement = Signal();
        bool oldExited = false;
        int starts = 0;
        await using var platform = Create(async (tier, _) =>
        {
            Interlocked.Increment(ref starts);
            if (tier == "second")
            {
                oldExited.ShouldBeTrue();
                replacement.TrySetResult();
                await UntilShutdownAsync();
                return 0;
            }

            using var registration = AppEnvironment.RegisterShutdown(() => stopping.TrySetResult());
            started.TrySetResult();
            await allowExit.Task;
            oldExited = true;
            return 0;
        });
        try
        {
            var provider = TestResources.Workloads(platform);
            var workload = TestResources.Workload();
            var context = TestResources.Context(workload);
            await provider.ReconcileAsync(context);
            await started.Task.WaitAsync(_testTimeout);

            workload.Properties!.Tier = "second";
            (await provider.ReconcileAsync(context)).State.ShouldBe(ProviderResourceReconcileState.Pending);
            await stopping.Task.WaitAsync(_testTimeout);
            (await provider.ReconcileAsync(context)).State.ShouldBe(ProviderResourceReconcileState.Pending);
            replacement.Task.IsCompleted.ShouldBeFalse();
            Volatile.Read(ref starts).ShouldBe(1);

            allowExit.TrySetResult();
            await WaitForAsync(provider, context, ProviderResourceReconcileState.Ready);
            await replacement.Task.WaitAsync(_testTimeout);
            Volatile.Read(ref starts).ShouldBe(2);
        }
        finally
        {
            allowExit.TrySetResult();
        }
    }

    [Fact(DisplayName = TestResources.DisplayPrefix + "Readiness: Should wait for a successful HTTP response on the declared route")]
    public async Task Reconcile_WithReadinessProbe_ShouldWaitForHttpSuccess()
    {
        var probed = Signal();
        var allowSuccess = Signal();
        await using var platform = Create(async (_, _) =>
        {
            using var listener = Listen("http");
            using var shutdown = new CancellationTokenSource();
            using var registration = AppEnvironment.RegisterShutdown(shutdown.Cancel);
            try
            {
                while (true)
                {
                    using var connection = await listener.AcceptTcpClientAsync(shutdown.Token);
                    using var stream = connection.GetStream();
                    using var reader = new StreamReader(stream);
                    string? request = await reader.ReadLineAsync(shutdown.Token);
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(shutdown.Token)))
                    {
                    }
                    request.ShouldBe("GET /ready HTTP/1.1");
                    byte[] response = allowSuccess.Task.IsCompleted
                        ? "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray()
                        : "HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
                    await stream.WriteAsync(response, shutdown.Token);
                    probed.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                return 0;
            }
        });
        var workload = TestResources.Workload();
        workload.Properties!.Ports.Add(new WorkloadPort("http", 8080));
        workload.Properties!.Readiness = new WorkloadProbe("http", "/ready");
        var provider = TestResources.Workloads(platform);
        var context = TestResources.Context(workload);

        await TestResources.ObserveAsync(async () =>
        {
            var observation = await provider.ReconcileAsync(context);
            observation.State.ShouldBe(ProviderResourceReconcileState.Pending);
            return probed.Task.IsCompleted;
        }, static received => received);

        allowSuccess.TrySetResult();
        var ready = await WaitForAsync(provider, context, ProviderResourceReconcileState.Ready);
        ready.Outputs.ShouldContainKey("url");
    }

    [Theory(DisplayName = TestResources.DisplayPrefix + "Release: Should wait for the entry point and report a shutdown timeout")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_RunningProgram_ShouldDrainAndForget(bool timesOut)
    {
        var started = Signal();
        var stopping = Signal();
        var allowExit = Signal();
        var execution = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var platform = Create((_, _) =>
        {
            var task = RunAsync();
            execution.TrySetResult(task);
            return task;
        }, timesOut ? TimeSpan.Zero : null);

        try
        {
            var provider = TestResources.Workloads(platform);
            var context = TestResources.Context(TestResources.Workload());
            await provider.ReconcileAsync(context);
            await started.Task.WaitAsync(_testTimeout);

            (await provider.ReleaseAsync(context)).ShouldBeFalse();
            await stopping.Task.WaitAsync(_testTimeout);
            if (timesOut)
            {
                var failed = await provider.ReconcileAsync(context);
                failed.State.ShouldBe(ProviderResourceReconcileState.Failed);
                failed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("ShutdownTimedOut");
                await platform.DisposeAsync();
                (await execution.Task).IsCompleted.ShouldBeFalse();
            }

            allowExit.TrySetResult();
            await TestResources.ObserveAsync(() => provider.ReleaseAsync(context), static released => released);
            (await provider.ReleaseAsync(context)).ShouldBeTrue();
            (await execution.Task).IsCompletedSuccessfully.ShouldBeTrue();
        }
        finally
        {
            allowExit.TrySetResult();
        }

        async Task<int> RunAsync()
        {
            using var registration = AppEnvironment.RegisterShutdown(() => stopping.TrySetResult());
            started.TrySetResult();
            await allowExit.Task;
            return 0;
        }
    }

    [Theory(DisplayName = TestResources.DisplayPrefix + "Reconcile: Should report exceptions, unexpected exits and successful one-shot programs")]
    [InlineData(true, false, 0, ProviderResourceReconcileState.Failed, "fixture threw")]
    [InlineData(false, false, 0, ProviderResourceReconcileState.Failed, "exit code 0")]
    [InlineData(false, false, 23, ProviderResourceReconcileState.Failed, "exit code 23")]
    [InlineData(false, true, 23, ProviderResourceReconcileState.Failed, "exit code 23")]
    [InlineData(false, true, 0, ProviderResourceReconcileState.Ready, null)]
    public async Task Reconcile_CompletedEntry_ShouldReportOutcome(bool throws, bool oneShot, int exitCode,
        ProviderResourceReconcileState state, string? message)
    {
        int starts = 0;
        await using var platform = Create((_, _) =>
        {
            Interlocked.Increment(ref starts);
            return throws ? throw new InvalidOperationException("fixture threw") : Task.FromResult(exitCode);
        });
        var workload = TestResources.Workload();
        workload.Properties!.OneShot = oneShot;
        var provider = TestResources.Workloads(platform);
        var context = TestResources.Context(workload);

        var result = await WaitForAsync(provider, context, state);

        if (message is null)
        {
            result.Diagnostics.ShouldBeEmpty();
        }
        else
        {
            var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
            diagnostic.Message.ShouldContain(message);
            diagnostic.Resource.ShouldBe(workload.Id);
        }
        (await provider.ReconcileAsync(context)).State.ShouldBe(state);
        Volatile.Read(ref starts).ShouldBe(1);
    }

    [Theory(DisplayName = TestResources.DisplayPrefix + "Reconcile: Should refuse an unavailable program, an image or a missing output")]
    [InlineData("ProgramEntryMissing")]
    [InlineData("ImageUnsupported")]
    [InlineData("SettingOutputMissing")]
    public async Task Reconcile_UnsupportedPlan_ShouldDiagnoseWithoutStarting(string diagnosticCode)
    {
        int starts = 0;
        await using var platform = Create((_, _) => Task.FromResult(Interlocked.Increment(ref starts)));
        var workload = TestResources.Workload();
        if (diagnosticCode == "ProgramEntryMissing")
        {
            workload.Properties!.Program = new ProgramInfo { ProjectPath = TestResources.Project.ToUpperInvariant() };
        }
        if (diagnosticCode == "ImageUnsupported")
        {
            workload.Properties!.Program = null;
            workload.Properties!.Image = "example:1";
        }
        if (diagnosticCode == "SettingOutputMissing")
        {
            workload.Properties!.Settings.Add("Dependency", new ResourceValue<string>.Output(
                new ResourceOutputReference(
                    new ResourceAddress(TestResources.Application, ResourceId.GetWorkloadId("upstream")), "url")));
        }

        var result = await TestResources.Workloads(platform).ReconcileAsync(TestResources.Context(workload));

        result.State.ShouldBe(ProviderResourceReconcileState.Failed);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(diagnosticCode);
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Resource.ShouldBe(workload.Id);
        Volatile.Read(ref starts).ShouldBe(0);
    }

    [Fact(DisplayName = TestResources.DisplayPrefix + "Dispose: Should drain programs with the same declared port in reverse start order")]
    public async Task Dispose_TwoPrograms_ShouldDrainInReverseOrderAndRejectReconcile()
    {
        var stopped = new ConcurrentQueue<string>();
        var exits = new ConcurrentDictionary<string, Task>();
        await using var platform = Create((_, _) =>
        {
            string resource = AppEnvironment.GetValue(AppEnvironment.Variables.Resource)!;
            var execution = RunAsync(resource);
            exits[resource] = execution;
            return execution;
        });
        var provider = TestResources.Workloads(platform);
        var first = TestResources.Workload("first");
        first.Properties!.Ports.Add(new WorkloadPort("http", 8080));
        var second = TestResources.Workload("second");
        second.Properties!.Ports.Add(new WorkloadPort("http", 8080));
        var firstContext = TestResources.Context(first);
        var secondContext = TestResources.Context(second);

        var firstReady = await WaitForAsync(provider, firstContext, ProviderResourceReconcileState.Ready);
        var secondReady = await WaitForAsync(provider, secondContext, ProviderResourceReconcileState.Ready);
        firstReady.Outputs["port.http"].ShouldNotBe(secondReady.Outputs["port.http"]);

        await Task.WhenAll(platform.DisposeAsync().AsTask(), platform.DisposeAsync().AsTask());

        stopped.ToArray().ShouldBe([secondContext.Address.Value, firstContext.Address.Value]);
        exits[firstContext.Address.Value].IsCompletedSuccessfully.ShouldBeTrue();
        exits[secondContext.Address.Value].IsCompletedSuccessfully.ShouldBeTrue();
        var disposed = await provider.ReconcileAsync(firstContext);
        disposed.State.ShouldBe(ProviderResourceReconcileState.Failed);
        disposed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("PlatformDisposed");

        async Task<int> RunAsync(string resource)
        {
            using var listener = Listen("http");
            await UntilShutdownAsync();
            stopped.Enqueue(resource);
            return 0;
        }
    }

    private static IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> Programs(Func<string?, string[], Task<int>> entry)
        => new Dictionary<string, Func<string?, string[], Task<int>>> { [TestResources.Project] = entry };

    private static InProcessPlatform Create(Func<string?, string[], Task<int>> entry, TimeSpan? shutdownTimeout = null)
        => new(Programs(entry), AppContext.BaseDirectory, shutdownTimeout);

    private static Task<ProviderResourceReconcileResult> WaitForAsync(
        IResourceManagerProvider provider, ProviderResourceOperationContext context, ProviderResourceReconcileState state)
        => TestResources.ObserveAsync(() => provider.ReconcileAsync(context), result =>
        {
            if (state != ProviderResourceReconcileState.Failed)
            {
                result.State.ShouldNotBe(ProviderResourceReconcileState.Failed, string.Join(", ", result.Diagnostics));
            }
            return result.State == state;
        });

    private static TcpListener Listen(string name)
    {
        AppEnvironment.TryGetPort(AppEnvironment.Variables.Endpoint(name, "PORT"), out int port).ShouldBeTrue();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        return listener;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task UntilShutdownAsync()
    {
        var stopped = Signal();
        using var registration = AppEnvironment.RegisterShutdown(() => stopped.TrySetResult());
        await stopped.Task;
    }

    private sealed record Invocation(string? Tier, string[] Args, string? Application, string? Resource, string? Platform,
        string? EnvironmentTier, string? Host, string? Scheme, string? Literal, string? Recorded, string? Mount, int Port);
}
