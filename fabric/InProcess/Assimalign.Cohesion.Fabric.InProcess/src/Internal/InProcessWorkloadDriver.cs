using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

namespace Assimalign.Cohesion.Fabric.InProcess.Internal;

internal sealed class InProcessWorkloadDriver(
    IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> programs,
    IFabricFaultClassifier classifier) : IWorkloadDriver<InProcessWorkloadOptions>
{
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(100);
    private readonly object _gate = new();
    private readonly Dictionary<ResourceUid, TrackedWorkload> _workloads = [];

    public WorkloadCapabilities Capabilities => InProcessPlatform.WorkloadCapabilities;

    public FabricDiagnostics Validate(WorkloadView<InProcessWorkloadOptions> workload)
        => Capabilities.Check(workload.Spec, InProcessPlatform.PlatformName, workload.Environment.Policy);

    public ValueTask<FabricDiagnostics> PreflightAsync(WorkloadView<InProcessWorkloadOptions> workload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Validate(workload));
    }

    public ValueTask<WorkloadObservation> ReconcileAsync(
        WorkloadView<InProcessWorkloadOptions> workload, FabricOperation operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(Reconcile(workload));
        }
    }

    private WorkloadObservation Reconcile(WorkloadView<InProcessWorkloadOptions> workload)
    {
        var resource = workload.Resource;
        _workloads.TryGetValue(resource.Uid, out var tracked);
        if (tracked is not null && (tracked.Releasing || resource.Generation < tracked.Generation))
        {
            return Observe(tracked.Run, resource.Uid);
        }

        var validation = Validate(workload);
        if (validation.HasErrors)
        {
            return Failed(resource.Uid, workload.Spec.Source.Program, InProcessFaultReasons.WorkloadInvalid,
                validation.Items.First(item => item.Severity == FabricDiagnosticSeverity.Error).Message);
        }

        var current = tracked?.Run;
        if (workload.Spec.Replicas == 0)
        {
            tracked ??= new TrackedWorkload();
            tracked.Generation = resource.Generation;
            _workloads[resource.Uid] = tracked;
            current?.Stop();
            return Observe(current, resource.Uid);
        }

        if (current is not null && resource.Generation == current.Generation)
        {
            return Observe(current, resource.Uid);
        }

        if (workload.Spec.Source.Program is not { } program || !programs.TryGetValue(program, out var bridge))
        {
            return Failed(resource.Uid, workload.Spec.Source.Program, InProcessFaultReasons.ProgramMissing);
        }

        tracked ??= new TrackedWorkload();
        tracked.Generation = resource.Generation;
        if (current is not null)
        {
            current.Stop();
            if (!current.IsComplete)
            {
                return Observe(current, resource.Uid);
            }

            current.Dispose();
        }

        tracked.Run = new Run(workload, bridge);
        _workloads[resource.Uid] = tracked;
        return Observe(tracked.Run, resource.Uid);
    }

    public ValueTask<ResourceReleaseResult> ReleaseAsync(WorkloadView<InProcessWorkloadOptions> workload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var uid = workload.Resource.Uid;
            if (_workloads.TryGetValue(uid, out var tracked) && tracked.Run is { } run)
            {
                tracked.Releasing = true;
                run.Stop();
                if (!run.IsComplete)
                {
                    return ValueTask.FromResult(new ResourceReleaseResult(false, [], _pollInterval));
                }

                run.Dispose();
            }

            _workloads.Remove(uid);
            return ValueTask.FromResult(new ResourceReleaseResult(true, []));
        }
    }

    private WorkloadObservation Observe(Run? run, ResourceUid uid)
    {
        if (run is null)
        {
            return Observation("Stopped", ProvisioningState.Succeeded);
        }

        if (!run.IsComplete)
        {
            return run.Stopping
                ? Observation("Stopping", ProvisioningState.Provisioning, requeueAfter: _pollInterval)
                : Observation("Running", ProvisioningState.Succeeded, requeueAfter: _pollInterval);
        }

        var exit = run.Execution.Result;
        if ((exit.Error ?? run.StopError) is { } error)
        {
            return Failed(uid, run.Program, InProcessFaultReasons.EntryPointThrew, error.Message, exit.Code);
        }

        if (exit.Code != 0 || (!run.Stopping && !run.OneShot))
        {
            return Failed(uid, run.Program, InProcessFaultReasons.EntryPointExited,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ProgramExited, exit.Code), exit.Code);
        }

        return Observation("Exited", ProvisioningState.Succeeded, exit.Code);
    }

    private WorkloadObservation Failed(ResourceUid uid, string? program, string reason, string? message = null, int? exitCode = null)
    {
        var detail = new PlatformDetail(InProcessPlatform.PlatformName, reason, program, message, [], null);
        return Observation("Failed", ProvisioningState.Failed, exitCode, fault: classifier.Classify(detail, uid));
    }

    private static WorkloadObservation Observation(
        string status, ProvisioningState state, int? exitCode = null, TimeSpan? requeueAfter = null, FabricFault? fault = null)
    {
        var outputs = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["platform.inprocess"] = JsonSerializer.SerializeToElement(new RunStatus(status, exitCode), InProcessJsonContext.Default.RunStatus),
        };
        var condition = new FabricCondition("Ready", status == "Running" ? ConditionStatus.True : ConditionStatus.False,
            fault?.Platform.Reason ?? status, fault?.Message, Platform: fault?.Platform);
        return new WorkloadObservation(state, [condition], outputs, fault is null ? [] : [fault], requeueAfter);
    }

    internal sealed record RunStatus(string Status, int? ExitCode);

    private sealed record Exit(int? Code, Exception? Error = null);

    private sealed class TrackedWorkload
    {
        internal long Generation { get; set; }
        internal Run? Run { get; set; }
        internal bool Releasing { get; set; }
    }

    private sealed class Run
    {
        private readonly CancellationTokenSource _shutdown = new();
        private Task? _stop;

        internal Run(WorkloadView<InProcessWorkloadOptions> workload, Func<string?, string[], Task<int>> bridge)
        {
            var resource = workload.Resource;
            var source = workload.Spec.Source;
            Generation = resource.Generation;
            Program = source.Program!;
            OneShot = workload.Spec.OneShot;

            var variables = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [AppEnvironment.Variables.Platform] = InProcessPlatform.PlatformName.Value,
                [AppEnvironment.Variables.Resource] = resource.Id.Value,
                [AppEnvironment.Variables.Revision] = Generation.ToString(CultureInfo.InvariantCulture),
            };
            if (source.Tier is { } tier)
            {
                variables.Add(AppEnvironment.Variables.Tier, tier);
            }

            if (workload.Extension?.DeclaredContentRoot is { } contentRoot)
            {
                variables.Add(AppEnvironment.Variables.ContentRoot, contentRoot);
            }

            var scope = AppEnvironmentScope.Create(variables, _shutdown.Token);
            Execution = Task.Run(() => ExecuteAsync(scope, bridge, source.Tier));
        }

        internal long Generation { get; }
        internal string Program { get; }
        internal bool OneShot { get; }
        internal Task<Exit> Execution { get; }
        internal bool Stopping => _stop is not null;
        internal bool IsComplete => Execution.IsCompleted && (_stop?.IsCompleted ?? true);
        internal Exception? StopError => _stop?.Exception?.GetBaseException();

        internal void Stop()
        {
            if (_stop is null && !Execution.IsCompleted)
            {
                _stop = _shutdown.CancelAsync();
            }
        }

        internal void Dispose()
        {
            // Release can remove a run before another reconcile observes its shutdown callbacks.
            _ = StopError;
            _shutdown.Dispose();
        }

        private static async Task<Exit> ExecuteAsync(
            AppEnvironmentScope scope, Func<string?, string[], Task<int>> bridge, string? tier)
        {
            using var restore = AppEnvironment.Enter(scope);
            try
            {
                return new Exit(await bridge(tier, []).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (scope.Shutdown.IsCancellationRequested)
            {
                return new Exit(0);
            }
            catch (Exception error)
            {
                return new Exit(null, error);
            }
        }
    }
}
