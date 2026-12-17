using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Workloads;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

internal sealed class InProcessWorkloadResourceProvider : WorkloadResourceProvider
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ResourceAddress, InProcessWorkloadRun> _runs = new();
    private readonly FrozenDictionary<string, Func<string?, string[], Task<int>>> _programs;
    private readonly string _contentRoot;
    private readonly TimeSpan _shutdownTimeout;
    private Task? _disposal;
    private long _startOrder;

    internal InProcessWorkloadResourceProvider(IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> programs,
        string contentRoot, TimeSpan shutdownTimeout)
    {
        _programs = programs.ToFrozenDictionary(StringComparer.Ordinal);
        _contentRoot = contentRoot;
        _shutdownTimeout = shutdownTimeout;
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposal is not null;
            }
        }
    }

    protected override Task<ProviderResourcePlan> PlanAsync(WorkloadResource workload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderResourcePlan());
    }

    public override ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(Reconcile(context));
        }
    }

    public override ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_runs.TryGetValue(context.Address, out var run))
            {
                return ValueTask.FromResult(true);
            }

            run.RequestStop();
            if (!run.Execution.IsCompleted)
            {
                return ValueTask.FromResult(false);
            }

            _runs.Remove(context.Address);
            return ValueTask.FromResult(true);
        }
    }

    internal ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposal ??= DrainAsync(_runs.Values.OrderByDescending(static run => run.StartOrder).ToArray());
            return new ValueTask(_disposal);
        }
    }

    internal Task WaitForProgramsAsync()
    {
        lock (_gate)
        {
            return Task.WhenAll(_runs.Values.Select(static run => run.Execution));
        }
    }

    private async Task DrainAsync(InProcessWorkloadRun[] runs)
    {
        foreach (var run in runs)
        {
            TimeSpan remaining;
            lock (_gate)
            {
                run.RequestStop();
                remaining = run.ShutdownRemaining(_shutdownTimeout);
            }

            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    await run.Execution.WaitAsync(remaining).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // A later reconcile can report this run's timeout. The program keeps its shutdown signal.
                }
            }

            lock (_gate)
            {
                if (run.Execution.IsCompleted)
                {
                    _runs.Remove(run.Address);
                }
            }
        }
    }

    private ProviderResourceReconcileResult Reconcile(ProviderResourceOperationContext context)
    {
        _runs.TryGetValue(context.Address, out var run);
        if (_disposal is not null)
        {
            var result = InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.PlatformDisposed),
                InProcessErrorMessages.PlatformDisposed);
            return run is not null && HasStopTimedOut(run)
                ? ShutdownTimedOut(context.Address, [.. result.Diagnostics])
                : result;
        }

        if (context.Resource is not WorkloadResource { Properties: { } properties })
        {
            return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.PropertiesMissing),
                InProcessErrorMessages.PropertiesMissing, "properties");
        }
        var diagnostics = new List<ResourceDiagnostic>();
        if (properties.Replicas > 1)
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, nameof(InProcessErrorMessages.ReplicasLimited),
                string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.ReplicasLimited, properties.Replicas), "replicas")
            {
                Resource = context.Address.Resource,
            });
        }

        if (run is not null && HasStopTimedOut(run))
        {
            return ShutdownTimedOut(context.Address, diagnostics);
        }
        if (properties.Program?.ProjectPath is not { Length: > 0 } project || string.IsNullOrWhiteSpace(project))
        {
            if (!string.IsNullOrWhiteSpace(properties.Image) || !string.IsNullOrWhiteSpace(properties.Program?.Image))
            {
                return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.ImageUnsupported),
                    InProcessErrorMessages.ImageUnsupported, string.IsNullOrWhiteSpace(properties.Image) ? "program.image" : "image", diagnostics);
            }
            return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.ProgramPathMissing),
                InProcessErrorMessages.ProgramPathMissing, "program.projectPath", diagnostics);
        }
        if (!_programs.TryGetValue(project, out var entry) || entry is null)
        {
            return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.ProgramEntryMissing),
                string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.ProgramEntryMissing, project), "program.projectPath", diagnostics);
        }
        if (properties.Readiness is { } probe && (!properties.Ports.Any(port => port.Name == probe.Port
                && port.Protocol == WorkloadPortProtocol.Tcp) || probe.Path is not { Length: > 0 } || probe.Path[0] != '/'
                || probe.Period < TimeSpan.Zero))
        {
            return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.ReadinessInvalid),
                InProcessErrorMessages.ReadinessInvalid, "readiness", diagnostics);
        }
        if (properties.Readiness is null && !properties.OneShot && properties.Ports.Any(static port => port.Protocol == WorkloadPortProtocol.Udp))
        {
            return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.UdpReadinessUnsupported),
                InProcessErrorMessages.UdpReadinessUnsupported, "ports", diagnostics);
        }

        var settings = ResolveSettings(context, properties, diagnostics);
        if (settings is null)
        {
            return new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Failed, Diagnostics = diagnostics };
        }

        var plan = new InProcessWorkloadPlan(project, properties.Tier, properties.OneShot, properties.Readiness,
            properties.Ports.Select(static port => (port.Name, port.Protocol)).OrderBy(static port => port.Name, StringComparer.Ordinal).ToArray(),
            properties.Mounts.OrderBy(static mount => mount.Volume.Value, StringComparer.Ordinal).ThenBy(static mount => mount.Path, StringComparer.Ordinal).ToArray(),
            settings);

        if (run is not null)
        {
            if (run.StoppingSince is null && run.Plan.Matches(plan))
            {
                return run.Observe(diagnostics);
            }

            run.RequestStop();
            if (!run.Execution.IsCompleted)
            {
                return HasStopTimedOut(run) ? ShutdownTimedOut(context.Address, diagnostics) : InProcessWorkloadRun.Pending(diagnostics);
            }
            _runs.Remove(context.Address);
        }

        try
        {
            var allocatedPorts = _runs.Values.SelectMany(static run => run.Ports.Select(static port => port.Number)).ToHashSet();
            _runs.Add(context.Address, new InProcessWorkloadRun(context.Address, plan, ++_startOrder, entry, _contentRoot, allocatedPorts));
        }
        catch (Exception exception) when (exception is ArgumentException or SocketException)
        {
            return InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.ProgramStartFailed),
                string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.ProgramStartFailed, exception.Message), diagnostics: diagnostics);
        }
        return InProcessWorkloadRun.Pending(diagnostics);
    }

    private static (string Key, ResourceValue<string> Source, string Value)[]? ResolveSettings(
        ProviderResourceOperationContext context, WorkloadResourceProperties properties, List<ResourceDiagnostic> diagnostics)
    {
        var settings = new List<(string Key, ResourceValue<string> Source, string Value)>(properties.Settings.Count);
        foreach (var setting in properties.Settings.OrderBy(static setting => setting.Key, StringComparer.Ordinal))
        {
            string code;
            string message;
            switch (setting.Value)
            {
                case ResourceValue<string>.Literal { Value: { } literal }:
                    settings.Add((setting.Key, setting.Value, literal));
                    continue;
                case ResourceValue<string>.Output output when context.Outputs.TryGetValue(output.Reference, out var value) && value is not null:
                    settings.Add((setting.Key, setting.Value, value));
                    continue;
                case ResourceValue<string>.Output output:
                    code = nameof(InProcessErrorMessages.SettingOutputMissing);
                    message = string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.SettingOutputMissing,
                        setting.Key, output.Reference.OutputName, output.Reference.Address.Resource);
                    break;
                default:
                    code = nameof(InProcessErrorMessages.SettingValueInvalid);
                    message = string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.SettingValueInvalid, setting.Key);
                    break;
            }
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, code, message, $"settings.{setting.Key}")
            {
                Resource = context.Address.Resource,
            });
        }
        return settings.Count == properties.Settings.Count ? [.. settings] : null;
    }

    private bool HasStopTimedOut(InProcessWorkloadRun run)
        => run.StoppingSince is not null && !run.Execution.IsCompleted && run.ShutdownRemaining(_shutdownTimeout) <= TimeSpan.Zero;

    private ProviderResourceReconcileResult ShutdownTimedOut(ResourceAddress address, List<ResourceDiagnostic> diagnostics)
        => InProcessDiagnostics.Failed(address, nameof(InProcessErrorMessages.ShutdownTimedOut),
            string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.ShutdownTimedOut, _shutdownTimeout), diagnostics: diagnostics);
}
