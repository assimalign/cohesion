using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Deploys, reads and changes one application's resources. One operation runs at a time per application.
/// </summary>
internal sealed class ResourceManagerApplication
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ApplicationId _application;
    private readonly IReadOnlyDictionary<ResourceCategory, IResourceManagerProvider> _providers;
    private readonly IResourceManagerStateStore _store;
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeProvider _timeProvider;

    public ResourceManagerApplication(ApplicationId application,
        IReadOnlyDictionary<ResourceCategory, IResourceManagerProvider> providers, IResourceManagerStateStore store,
        TimeSpan readinessTimeout, TimeProvider timeProvider)
    {
        _application = application;
        _providers = providers;
        _store = store;
        _readinessTimeout = readinessTimeout;
        _timeProvider = timeProvider;
    }

    public async ValueTask<ResourceDeployResult> DeployAsync(ResourceManagerManifest manifest, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _store.GetAsync(_application, cancellationToken).ConfigureAwait(false);
            var revision = current?.Revision ?? 0;
            var diagnostics = new List<ResourceDiagnostic>();

            // (c) Validate every entry and require a provider for its category.
            foreach (var entry in manifest.ApplyEntries)
            {
                var validation = new ResourceValidationContext();
                await entry.ValidateAsync(validation, cancellationToken).ConfigureAwait(false);
                diagnostics.AddRange(Stamp(validation.Diagnostics, entry.Resource.Id));
                RequireProvider(entry.Resource, diagnostics);
            }
            if (HasError(diagnostics))
            {
                return new ResourceDeployResult(revision, diagnostics);
            }

            // (d) Plan every entry and its children.
            var planned = new List<DeployedResource>(manifest.ApplyEntries.Count);
            foreach (var entry in manifest.ApplyEntries)
            {
                var deployed = await PlanAsync(entry, diagnostics, cancellationToken).ConfigureAwait(false);
                if (deployed is not null)
                {
                    planned.Add(deployed);
                }
            }
            if (HasError(diagnostics))
            {
                return new ResourceDeployResult(revision, diagnostics);
            }

            // (e) Apply in order, children before their owner.
            var outputs = current is null
                ? new Dictionary<ResourceOutputReference, string>()
                : new Dictionary<ResourceOutputReference, string>(current.Outputs);
            foreach (var deployed in planned)
            {
                if (!await ApplyAsync(deployed, outputs, diagnostics, cancellationToken).ConfigureAwait(false))
                {
                    return new ResourceDeployResult(revision, diagnostics);
                }
            }

            // (f) Release, in reverse apply order, what the stored state had and the new manifest does not.
            if (current is not null)
            {
                var kept = planned.Select(static deployed => deployed.Resource.Id).ToHashSet();
                for (var index = current.Resources.Count - 1; index >= 0; index--)
                {
                    var removed = current.Resources[index];
                    if (!kept.Contains(removed.Resource.Id))
                    {
                        await ReleaseAsync(removed, outputs, diagnostics, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // (g) Store the new state and raise the revision.
            revision = checked(revision + 1);
            await _store.SaveAsync(_application, new ResourceManagerApplicationSnapshot(revision, planned, outputs), cancellationToken)
                .ConfigureAwait(false);
            return new ResourceDeployResult(revision, diagnostics);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<IResource> GetResourceAsync(ResourceId resource, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return Find(current, resource).Resource;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IResource resource;
        IResourceActionProvider provider;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (request.Revision != current.Revision)
            {
                throw new InvalidOperationException(ResourceManagerErrorMessages.RevisionChanged);
            }

            resource = Find(current, request.Resource).Resource;

            // A resource's actions are those its category's provider declares.
            var action = _providers.TryGetValue(resource.Category, out var candidate) && candidate is IResourceActionProvider actions
                ? actions.Actions.FirstOrDefault(declared => declared is not null && string.Equals(declared.Name, request.Action, StringComparison.Ordinal))
                : null;
            if (action is null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.ActionNotExposed, request.Action, request.Resource));
            }
            if (!action.InputType.IsInstanceOfType(request.Input))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.ActionInputMismatch, request.Action, action.InputType.Name), nameof(request));
            }
            provider = (IResourceActionProvider)candidate!;
        }
        finally
        {
            _gate.Release();
        }

        var result = await provider.InvokeActionAsync(new ResourceActionContext(resource, request), cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(result);
        return result;
    }

    public async ValueTask<ResourceValidationContext> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (request.Revision != current.Revision)
            {
                throw new InvalidOperationException(ResourceManagerErrorMessages.RevisionChanged);
            }

            var existing = Find(current, request.Resource.Resource);
            var changed = existing.Definition.WithChanges(request.Changes);
            var checks = new ResourceValidationContext();
            await changed.ValidateAsync(checks, cancellationToken).ConfigureAwait(false);
            var validation = new ResourceValidationContext();
            foreach (var diagnostic in Stamp(checks.Diagnostics, changed.Resource.Id))
            {
                validation.AddDiagnostic(diagnostic);
            }
            if (validation.HasError)
            {
                return validation;
            }

            var revision = checked(current.Revision + 1);
            var diagnostics = new List<ResourceDiagnostic>();
            var deployed = await PlanAsync(changed, diagnostics, cancellationToken).ConfigureAwait(false);
            var outputs = new Dictionary<ResourceOutputReference, string>(current.Outputs);
            var applied = deployed is not null && !HasError(diagnostics) &&
                await ApplyAsync(deployed, outputs, diagnostics, cancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in diagnostics)
            {
                validation.AddDiagnostic(diagnostic);
            }
            if (!applied)
            {
                return validation;
            }

            var resources = current.Resources
                .Select(resource => resource.Resource.Id.Equals(deployed!.Resource.Id) ? deployed : resource)
                .ToArray();
            await _store.SaveAsync(_application, current with { Revision = revision, Resources = resources, Outputs = outputs }, cancellationToken)
                .ConfigureAwait(false);
            return validation;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<DeployedResource?> PlanAsync(ResourceDefinition entry, List<ResourceDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        if (!RequireProvider(entry.Resource, diagnostics))
        {
            return null;
        }

        var plan = await _providers[entry.Resource.Category].PlanAsync(entry.Resource, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(plan);
        var childPlans = new List<ResourcePlan>(plan.Children.Count);
        foreach (var child in plan.Children)
        {
            ArgumentNullException.ThrowIfNull(child);
            if (!RequireProvider(child, diagnostics))
            {
                continue;
            }

            var childPlan = await _providers[child.Category].PlanAsync(child, cancellationToken).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(childPlan);
            if (childPlan.Children.Count > 0)
            {
                diagnostics.Add(Error(nameof(ResourceManagerErrorMessages.ChildNested), child.Id,
                    string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ChildNested, child.Id)));
            }
            childPlans.Add(childPlan);
        }
        return new DeployedResource(entry, plan, childPlans);
    }

    private async ValueTask<bool> ApplyAsync(DeployedResource deployed, Dictionary<ResourceOutputReference, string> outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        for (var index = 0; index < deployed.Plan.Children.Count; index++)
        {
            if (!await ReconcileAsync(deployed.Plan.Children[index], deployed.ChildPlans[index], outputs, diagnostics, cancellationToken)
                .ConfigureAwait(false))
            {
                return false;
            }
        }
        return await ReconcileAsync(deployed.Resource, deployed.Plan, outputs, diagnostics, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> ReconcileAsync(IResource resource, ResourcePlan plan, Dictionary<ResourceOutputReference, string> outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var context = CreateContext(resource, plan, outputs);
        var provider = _providers[resource.Category];
        var started = _timeProvider.GetTimestamp();
        var delay = TimeSpan.FromMilliseconds(25);
        var maxDelay = TimeSpan.FromSeconds(1);
        ResourceReconcileResult result;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result = await provider.ReconcileAsync(context, cancellationToken).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(result);
            if (result.State != ResourceReconcileState.Pending)
            {
                break;
            }

            var remaining = _readinessTimeout - _timeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var wait = delay < remaining ? delay : remaining;
            // Task.Delay uses whole milliseconds. Round up to avoid a zero-duration timer near the deadline.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), _timeProvider, cancellationToken)
                .ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks));
        }

        cancellationToken.ThrowIfCancellationRequested();
        diagnostics.AddRange(Stamp(result.Diagnostics, resource.Id));
        if (result.State == ResourceReconcileState.Pending)
        {
            diagnostics.Add(Error(nameof(ResourceManagerErrorMessages.ReconcileTimedOut), resource.Id,
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReconcileTimedOut, resource.Id, _readinessTimeout)));
            return false;
        }
        if (result.State != ResourceReconcileState.Ready)
        {
            if (!result.Diagnostics.Any(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error))
            {
                diagnostics.Add(Error(nameof(ResourceManagerErrorMessages.ReconcileFailed), resource.Id,
                    string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReconcileFailed, resource.Id)));
            }
            return false;
        }

        foreach (var output in result.Outputs)
        {
            outputs[new ResourceOutputReference(_application.Tenant.Name, _application.Name, resource.Id, output.Key)] = output.Value;
        }
        return true;
    }

    private async ValueTask ReleaseAsync(DeployedResource removed, Dictionary<ResourceOutputReference, string> outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        await ReleaseAsync(removed.Resource, removed.Plan, outputs, diagnostics, cancellationToken).ConfigureAwait(false);
        for (var index = removed.Plan.Children.Count - 1; index >= 0; index--)
        {
            await ReleaseAsync(removed.Plan.Children[index], removed.ChildPlans[index], outputs, diagnostics, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask ReleaseAsync(IResource resource, ResourcePlan plan, Dictionary<ResourceOutputReference, string> outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var released = _providers.TryGetValue(resource.Category, out var provider) &&
            await provider.ReleaseAsync(CreateContext(resource, plan, outputs), cancellationToken).ConfigureAwait(false);
        if (!released)
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, nameof(ResourceManagerErrorMessages.ReleaseIncomplete),
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReleaseIncomplete, resource.Id))
            {
                Resource = resource.Id,
            });
            return;
        }
        foreach (var reference in outputs.Keys.Where(reference => reference.Resource.Equals(resource.Id)).ToArray())
        {
            outputs.Remove(reference);
        }
    }

    private ResourceOperationContext CreateContext(IResource resource, ResourcePlan plan,
        Dictionary<ResourceOutputReference, string> outputs) => new()
        {
            Address = new ResourceAddress(_application, resource.Id),
            Resource = resource,
            Plan = plan,
            Outputs = new Dictionary<ResourceOutputReference, string>(outputs),
        };

    private async ValueTask<ResourceManagerApplicationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
        => await _store.GetAsync(_application, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.DeploymentMissing, _application));

    private static DeployedResource Find(ResourceManagerApplicationSnapshot snapshot, ResourceId resource)
        => snapshot.Resources.FirstOrDefault(deployed => deployed.Resource.Id.Equals(resource))
            ?? throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ResourceMissing, resource));

    private bool RequireProvider(IResource resource, List<ResourceDiagnostic> diagnostics)
    {
        if (_providers.ContainsKey(resource.Category))
        {
            return true;
        }
        diagnostics.Add(Error(nameof(ResourceManagerErrorMessages.ProviderMissing), resource.Id,
            string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ProviderMissing, resource.Id, resource.Category)));
        return false;
    }

    private static ResourceDiagnostic Error(string code, ResourceId resource, string message)
        => new(ResourceDiagnosticSeverity.Error, code, message) { Resource = resource };

    // Puts the resource on each diagnostic that names none; a resource a provider set is kept.
    private static IEnumerable<ResourceDiagnostic> Stamp(IEnumerable<ResourceDiagnostic> diagnostics, ResourceId resource)
        => diagnostics.Select(diagnostic => diagnostic.Resource is null ? diagnostic with { Resource = resource } : diagnostic);

    private static bool HasError(List<ResourceDiagnostic> diagnostics)
        => diagnostics.Exists(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
}
