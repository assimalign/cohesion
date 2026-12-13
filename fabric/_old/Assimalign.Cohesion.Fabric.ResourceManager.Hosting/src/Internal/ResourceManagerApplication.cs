using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Internal;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Deploys, reads and changes one application's resources. One operation runs at a time per application.
/// </summary>
internal sealed class ResourceManagerApplication
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ApplicationId _application;
    private readonly IReadOnlyDictionary<ResourceCategory, IResourceProvider> _providers;
    private readonly ResourceManagerPipeline _actions;
    private readonly ResourcePatchOptions _patchOptions;
    private readonly IResourceManagerStateStore _store;
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeProvider _timeProvider;

    public ResourceManagerApplication(ApplicationId application,
        IReadOnlyDictionary<ResourceCategory, IResourceProvider> providers, ResourceManagerPipeline actions,
        ResourcePatchOptions patchOptions, IResourceManagerStateStore store,
        TimeSpan readinessTimeout, TimeProvider timeProvider)
    {
        _application = application;
        _providers = providers;
        _actions = actions;
        _patchOptions = patchOptions;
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
                await entry.Resource.ValidateAsync(validation, cancellationToken).ConfigureAwait(false);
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

    public async ValueTask<ResourceApplicationResult> GetApplicationAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var summaries = Array.AsReadOnly(current.Resources.Select(static deployed => new ResourceSummary(deployed.Resource.Id,
                new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(deployed.Resource.Metadata, StringComparer.Ordinal))))
                .ToArray());
            return new ResourceApplicationResult(_application, current.Revision, summaries);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<ResourceReadResult> GetResourceAsync(ResourceId resource, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return new ResourceReadResult(Find(current, resource).Resource, current.Revision);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceActionRequest request,
        CancellationToken cancellationToken)
        => InvokeActionAsync(request.Resource, request.Revision, request.Action, request, null, cancellationToken);

    private async ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceId resourceId, long revision, string verb,
        ResourceActionRequest? request, Func<ResourceActionDefinition, object?>? read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Resource resource;
        ResourceManagerPipeline.RegisteredAction action;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (revision != current.Revision)
            {
                throw new ResourceRevisionConflictException();
            }

            resource = Find(current, resourceId).Resource;

            if (!_actions.TryGetAction(resource.Id.Category, verb, out var registered))
            {
                throw new ResourceRequestRefusedException(string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.ActionNotExposed, verb, resourceId));
            }
            action = registered;
            var input = read is null ? request!.Input : read(action.Definition);
            if (!action.Definition.InputType.IsInstanceOfType(input))
            {
                var message = ActionInputMismatch(action.Definition);
                if (read is not null)
                {
                    throw new ResourceDocumentInvalidException(message);
                }
                throw new ResourceRequestInvalidException(message);
            }
            request ??= new ResourceActionRequest(_application.Tenant, _application, resourceId, revision, verb, input!);
        }
        finally
        {
            _gate.Release();
        }

        return await action.InvokeAsync(new ResourceActionContext(request), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken)
        => ChangeAsync(request.Resource.Resource, request.Revision, definition =>
        {
            if (request.Patch is null || request.Patch.Changes.Any(static change => string.IsNullOrWhiteSpace(change.Key)))
            {
                throw new ResourceRequestInvalidException(ResourceManagerErrorMessages.ChangePropertyMissing);
            }
            return request.Patch.Apply(definition, _patchOptions, _application);
        }, cancellationToken);

    private async ValueTask<ResourceChangeResult> ChangeAsync(ResourceId resourceId, long revision,
        Func<ResourceDefinition, ResourceDefinition> apply, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (revision != current.Revision)
            {
                throw new ResourceRevisionConflictException();
            }

            var existing = Find(current, resourceId);
            ResourceDefinition changed;
            try
            {
                changed = apply(existing.Definition);
            }
            catch (InvalidOperationException exception)
            {
                throw new ResourceRequestRefusedException(exception.Message, exception);
            }
            catch (ArgumentException exception) when (exception is not ResourceRequestInvalidException)
            {
                throw new ResourceRequestInvalidException(exception);
            }
            catch (InvalidDataException exception)
            {
                throw new ResourceDocumentInvalidException(exception.Message, exception);
            }
            var checks = new ResourceValidationContext();
            await changed.Resource.ValidateAsync(checks, cancellationToken).ConfigureAwait(false);
            var diagnostics = new List<ResourceDiagnostic>(Stamp(checks.Diagnostics, changed.Resource.Id));
            if (HasError(diagnostics))
            {
                return new ResourceChangeResult(current.Revision, diagnostics);
            }

            var nextRevision = checked(current.Revision + 1);
            var deployed = await PlanAsync(changed, diagnostics, cancellationToken).ConfigureAwait(false);
            var outputs = new Dictionary<ResourceOutputReference, string>(current.Outputs);
            var applied = deployed is not null && !HasError(diagnostics) &&
                await ApplyAsync(deployed, outputs, diagnostics, cancellationToken).ConfigureAwait(false);
            if (!applied)
            {
                return new ResourceChangeResult(current.Revision, diagnostics);
            }

            var resources = current.Resources
                .Select(resource => resource.Resource.Id.Equals(deployed!.Resource.Id) ? deployed : resource)
                .ToArray();
            await _store.SaveAsync(_application, current with { Revision = nextRevision, Resources = resources, Outputs = outputs }, cancellationToken)
                .ConfigureAwait(false);
            return new ResourceChangeResult(nextRevision, diagnostics);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal ValueTask<ResourceChangeResult> ChangeAsync(ResourceId resource, ResourceChangeDocument document,
        CancellationToken cancellationToken)
        => ChangeAsync(resource, document.Revision, definition =>
            ResourcePatchDocument.ApplySerialized(definition, _patchOptions, _application, ReadChanges(document)), cancellationToken);

    internal ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceId resource, string verb, ResourceActionDocument document,
        CancellationToken cancellationToken)
        => InvokeActionAsync(resource, document.Revision, verb, null, action => ReadInput(document, action), cancellationToken);

    private static IReadOnlyList<KeyValuePair<string, ReadOnlyMemory<byte>>> ReadChanges(ResourceChangeDocument document)
    {
        if (document.Changes is null || document.Changes.Any(static change => string.IsNullOrWhiteSpace(change?.Property)))
        {
            throw new ResourceRequestInvalidException(ResourceManagerErrorMessages.ChangePropertyMissing);
        }
        return Array.ConvertAll(document.Changes, static change => new KeyValuePair<string, ReadOnlyMemory<byte>>(
            change.Property!, change.Value.ValueKind == JsonValueKind.Undefined
                ? ReadOnlyMemory<byte>.Empty
                : ResourceManagerHttpProtocol.DocumentBytes(change.Value)));
    }

    private static object? ReadInput(ResourceActionDocument document, ResourceActionDefinition action)
        => ReadValue(document.Input, reader =>
        {
            if (action.ReadInput is { } read)
            {
                return read(reader);
            }

            try
            {
                if ((action.InputType.IsPrimitive || action.InputType == typeof(string)) &&
                    ResourceManagerHttpJson.Default.GetTypeInfo(action.InputType) is { } contract)
                {
                    return reader.Deserialize(contract);
                }
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(ActionInputMismatch(action), exception);
            }

            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.HttpActionReaderMissing, action.Name));
        });

    private static string ActionInputMismatch(ResourceActionDefinition action)
        => string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ActionInputMismatch, action.Name, action.InputType.Name);

    private static object? ReadValue(JsonElement element, Func<JsonElement, object?> read)
    {
        try
        {
            return read(element);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            throw new ResourceDocumentInvalidException(exception.Message, exception);
        }
    }

    private async ValueTask<DeployedResource?> PlanAsync(ResourceDefinition entry, List<ResourceDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        if (!RequireProvider(entry.Resource, diagnostics))
        {
            return null;
        }

        var plan = await _providers[entry.Resource.Id.Category].PlanAsync(entry.Resource, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(plan);
        var childPlans = new List<ResourcePlan>(plan.Children.Count);
        foreach (var child in plan.Children)
        {
            ArgumentNullException.ThrowIfNull(child);
            if (!RequireProvider(child, diagnostics))
            {
                continue;
            }

            var childPlan = await _providers[child.Id.Category].PlanAsync(child, cancellationToken).ConfigureAwait(false);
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

    private async ValueTask<bool> ReconcileAsync(Resource resource, ResourcePlan plan, Dictionary<ResourceOutputReference, string> outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var context = CreateContext(resource, plan, outputs);
        var provider = _providers[resource.Id.Category];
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

    private async ValueTask ReleaseAsync(Resource resource, ResourcePlan plan, Dictionary<ResourceOutputReference, string> outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var released = _providers.TryGetValue(resource.Id.Category, out var provider) &&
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

    private ResourceOperationContext CreateContext(Resource resource, ResourcePlan plan,
        Dictionary<ResourceOutputReference, string> outputs) => new()
        {
            Address = new ResourceAddress(_application, resource.Id),
            Resource = resource,
            Plan = plan,
            Outputs = new Dictionary<ResourceOutputReference, string>(outputs),
        };

    private async ValueTask<ResourceManagerApplicationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
        => await _store.GetAsync(_application, cancellationToken).ConfigureAwait(false)
            ?? throw new ResourceNotDeployedException(string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.DeploymentMissing, _application));

    private static DeployedResource Find(ResourceManagerApplicationSnapshot snapshot, ResourceId resource)
        => snapshot.Resources.FirstOrDefault(deployed => deployed.Resource.Id.Equals(resource))
            ?? throw new ResourceNotDeployedException(string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ResourceMissing, resource));

    private bool RequireProvider(Resource resource, List<ResourceDiagnostic> diagnostics)
    {
        if (_providers.ContainsKey(resource.Id.Category))
        {
            return true;
        }
        diagnostics.Add(Error(nameof(ResourceManagerErrorMessages.ProviderMissing), resource.Id,
            string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ProviderMissing, resource.Id, resource.Id.Category)));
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
