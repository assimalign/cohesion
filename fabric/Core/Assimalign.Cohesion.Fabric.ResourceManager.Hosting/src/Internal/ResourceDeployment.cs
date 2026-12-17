using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceDeployment
{
    private readonly ResourceManagerApplicationContext _context;
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeProvider _clock;
    private readonly IReadOnlyDictionary<ResourceCategory, IResourceManagerProvider> _providers;

    internal ResourceDeployment(ResourceManagerApplicationContext context, TimeSpan readinessTimeout, TimeProvider clock)
    {
        _context = context;
        _readinessTimeout = readinessTimeout;
        _clock = clock;
        _providers = context.Providers.ToDictionary(provider => provider.Category);
    }

    internal async ValueTask<ResourceManagerResult<ResourceDeployResult>> ApplyAsync(ResourceModel model, ResourceManagerSnapshot? current,
        ResourceManagerOperations caller, CancellationToken cancellationToken, bool rebind = false)
    {
        var revision = current?.Revision ?? 0;
        long last;
        try
        {
            last = current?.Revision ?? await _context.Store.GetLastRevisionAsync(model.Scope, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (ResourceManagerOperations.IsStoreFailure(exception, readingDocument: true))
        {
            return ResourceManagerOperations.StoreFailure(revision);
        }
        var diagnostics = new List<ResourceDiagnostic>();
        var outputs = new DeploymentOutputs(model.Scope, _context.Store, caller);
        var planned = new List<PlanEntry>();
        byte[] manifest = [];
        try
        {
            if (model.Definitions.Any(entry => entry is null))
            {
                throw new ArgumentException(ResourceManagerErrorMessages.ModelInvalid);
            }
            foreach (var entry in model.Definitions)
            {
                if (entry.Category != entry.Resource.Id.Category)
                {
                    diagnostics.Add(Error(ResourceManagerErrorCodes.CategoryMismatchDiagnostic, entry.Resource.Id, ResourceManagerErrorMessages.CategoryMismatch));
                }
                await ValidateAsync(entry.Resource, diagnostics, cancellationToken).ConfigureAwait(false);
            }
            if (HasError(diagnostics))
            {
                return Failure(ResourceManagerErrorCodes.InvalidModel, revision, diagnostics);
            }

            manifest = await ResourceDocuments.WriteAsync(model, cancellationToken).ConfigureAwait(false);
            // Verify the persisted graph is readable before starting any provider operations.
            using var stream = new MemoryStream(manifest, false);
            var persisted = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream, cancellationToken).ConfigureAwait(false);
            // Replacing a definition leaves existing bindings pointing at its predecessor.
            // Resolve the whole changed graph through Core before planning its dependents.
            var selected = (rebind ? persisted : model).SelectPlatform(_context.Platform.Name);

            var documents = new Dictionary<ResourceId, ReadOnlyMemory<byte>>();
            foreach (var entry in selected.Definitions)
            {
                var resource = entry.Resource;
                var bytes = await ResourceDocuments.WriteAsync(resource, cancellationToken).ConfigureAwait(false);
                documents.Add(resource.Id, bytes);
                if (await outputs.InspectAsync(resource.Id, bytes, diagnostics, cancellationToken).ConfigureAwait(false) is { } denied)
                {
                    return denied with { Revision = revision };
                }
            }
            if (HasError(diagnostics))
            {
                return Failure(ResourceManagerErrorCodes.InvalidModel, revision, diagnostics);
            }

            var ordered = ResourceManagerManifest.Create(selected, outputs.Prerequisites);
            var ids = model.Definitions.Select(entry => entry.Resource.Id).ToHashSet();
            foreach (var resource in ordered.ApplyOrder)
            {
                var plan = await PlanAsync(resource, diagnostics, cancellationToken).ConfigureAwait(false);
                if (plan is null)
                {
                    return Failure(ResourceManagerErrorCodes.ReconcileFailed, revision, diagnostics);
                }
                foreach (var child in plan.Children)
                {
                    if (!ids.Add(child.Id))
                    {
                        diagnostics.Add(Error(ResourceManagerErrorCodes.ChildDuplicateDiagnostic, child.Id, ResourceManagerErrorMessages.ChildDuplicate));
                        continue;
                    }
                    await ValidateAsync(child, diagnostics, cancellationToken).ConfigureAwait(false);
                    if (HasError(diagnostics))
                    {
                        continue;
                    }
                    var childPlan = await PlanAsync(child, diagnostics, cancellationToken).ConfigureAwait(false);
                    if (childPlan is null)
                    {
                        return Failure(ResourceManagerErrorCodes.ReconcileFailed, revision, diagnostics);
                    }
                    if (childPlan.Children.Count != 0)
                    {
                        diagnostics.Add(Error(ResourceManagerErrorCodes.ChildNestedDiagnostic, child.Id, ResourceManagerErrorMessages.ChildNested));
                        continue;
                    }
                    var bytes = await ResourceDocuments.WriteAsync(child, cancellationToken).ConfigureAwait(false);
                    if (await outputs.InspectAsync(child.Id, bytes, diagnostics, cancellationToken).ConfigureAwait(false) is { } denied)
                    {
                        return denied with { Revision = revision };
                    }
                    planned.Add(new PlanEntry(child, childPlan, resource.Id, bytes));
                }
                planned.Add(new PlanEntry(resource, plan, null, documents[resource.Id]));
            }
            if (!HasError(diagnostics) && planned.Any(item => item.Owner.HasValue))
            {
                planned = OrderChildren(model.Scope, planned, outputs);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or JsonException or InvalidDataException or NotSupportedException)
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.InvalidModelDiagnostic, exception.Message));
        }

        if (HasError(diagnostics))
        {
            return Failure(ResourceManagerErrorCodes.InvalidModel, revision, diagnostics);
        }
        var next = checked(last + 1);
        var attempted = new List<DeployedResource>(planned.Count);
        ResourceManagerSnapshot snapshot;
        try
        {
            foreach (var item in planned)
            {
                var id = item.Resource.Id;
                cancellationToken.ThrowIfCancellationRequested();
                if (!outputs.Ready(id, diagnostics))
                {
                    return await ReconcileFailureAsync(model.Scope, current, attempted, diagnostics).ConfigureAwait(false);
                }

                // Even a provider that fails or throws may already have created the resource.
                attempted.Add(new DeployedResource(id, item.Owner, ProviderResourceReconcileState.Pending, item.Document));
                if (!await ReconcileAsync(model.Scope, item, outputs, diagnostics, cancellationToken).ConfigureAwait(false))
                {
                    return await ReconcileFailureAsync(model.Scope, current, attempted, diagnostics).ConfigureAwait(false);
                }
                attempted[^1] = attempted[^1] with { State = ProviderResourceReconcileState.Ready };
            }

            var kept = attempted.Select(item => item.Id).ToHashSet();
            snapshot = new ResourceManagerSnapshot(model.Scope, next, manifest, attempted.AsReadOnly(), outputs.Local)
            {
                PendingReleases = current is null ? [] : Recorded(current).Where(item => !kept.Contains(item.Id)).ToArray()
            };
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _context.Store.TryCommitAsync(snapshot, revision, cancellationToken).ConfigureAwait(false))
            {
                var recovered = await RecoverAsync(model.Scope, current, attempted, diagnostics, lostCompare: true).ConfigureAwait(false);
                return ResourceManagerOperations.Conflict(recovered) with { Diagnostics = diagnostics };
            }
        }
        catch (Exception exception)
        {
            // The caller can cancel the operation, but the lease must cover recording its effects.
            var recovered = await RecoverAsync(model.Scope, current, attempted, diagnostics).ConfigureAwait(false);
            if (ResourceManagerOperations.IsStoreFailure(exception))
            {
                return ResourceManagerOperations.StoreFailure(recovered) with { Diagnostics = diagnostics };
            }
            throw;
        }

        // The deployment is durable. No failure below this point can undo it or trigger compensation.
        if (snapshot.PendingReleases.Count != 0)
        {
            await ReleaseCommittedAsync(current!, snapshot, diagnostics, cancellationToken).ConfigureAwait(false);
        }
        return new ResourceDeployResult(model.Scope, next, diagnostics);
    }

    private async ValueTask ReleaseCommittedAsync(ResourceManagerSnapshot previous, ResourceManagerSnapshot committed,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var pending = committed.PendingReleases.ToList();
        try
        {
            await ReleaseAsync(previous, pending, diagnostics, cancellationToken, ResourceDiagnosticSeverity.Warning).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancellation or unreadable release data leaves the remaining IDs in the committed snapshot.
            var reported = diagnostics.Where(item => item.Code == ResourceManagerErrorCodes.ReleaseIncompleteDiagnostic)
                .Select(item => item.Resource).ToHashSet();
            foreach (var item in pending.Where(item => !reported.Contains(item.Id)))
            {
                diagnostics.Add(ReleaseIncomplete(item.Id));
            }
        }

        if (pending.Count == committed.PendingReleases.Count)
        {
            return;
        }
        try
        {
            var amended = committed with { PendingReleases = pending.AsReadOnly() };
            if (await _context.Store.TryCommitAsync(amended, committed.Revision, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (Exception)
        {
            // An idempotent retry can safely repeat even the confirmed releases.
        }
        var unconfirmed = pending.Select(item => item.Id).ToHashSet();
        foreach (var item in committed.PendingReleases.Where(item => !unconfirmed.Contains(item.Id)))
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, ResourceManagerErrorCodes.ReleaseAmendFailedDiagnostic,
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReleaseAmendFailed, item.Id)) { Resource = item.Id });
        }
    }

    private async ValueTask<ResourceManagerError> ReconcileFailureAsync(ResourceScope scope, ResourceManagerSnapshot? current,
        List<DeployedResource> attempted, List<ResourceDiagnostic> diagnostics)
    {
        var revision = await RecoverAsync(scope, current, attempted, diagnostics).ConfigureAwait(false);
        return Failure(ResourceManagerErrorCodes.ReconcileFailed, revision, diagnostics);
    }

    private async ValueTask<long> RecoverAsync(ResourceScope scope, ResourceManagerSnapshot? current,
        List<DeployedResource> attempted, List<ResourceDiagnostic> diagnostics, bool lostCompare = false)
    {
        var revision = current?.Revision ?? 0;
        var pending = attempted.ToList();
        try
        {
            var known = KnownResources(current);
            if (lostCompare)
            {
                // Compensating before reading the winner could remove one of its resources.
                current = await _context.Store.GetAsync(scope, CancellationToken.None).ConfigureAwait(false);
                revision = current?.Revision ?? 0;
                known.UnionWith(KnownResources(current));
            }
            pending.RemoveAll(item => known.Contains(item.Id));
            if (pending.Count == 0)
            {
                return revision;
            }

            // A failed first publish has no manifest to preserve. Undo it immediately when possible.
            // Upgrades also compensate new IDs, leaving the prior deployment's resources alone.
            var empty = await ResourceDocuments.WriteAsync(new ResourceModel(scope, []), CancellationToken.None).ConfigureAwait(false);
            var cleanup = new ResourceManagerSnapshot(scope, 0, empty, [], new Dictionary<ResourceOutputReference, string>());
            await ReleaseAsync(cleanup, pending, diagnostics, CancellationToken.None).ConfigureAwait(false);

            // An amendment can lose a compare to a direct store writer. Protect its resources on retry.
            for (var attempt = 0; pending.Count != 0 && attempt < 2; attempt++)
            {
                var amended = current ?? cleanup;
                var target = current?.Revision ??
                    checked(await _context.Store.GetLastRevisionAsync(scope, CancellationToken.None).ConfigureAwait(false) + 1);
                var recovery = amended with
                {
                    Revision = target,
                    PendingReleases = [.. amended.PendingReleases, .. pending]
                };
                if (await _context.Store.TryCommitAsync(recovery, revision, CancellationToken.None).ConfigureAwait(false))
                {
                    return target;
                }
                current = await _context.Store.GetAsync(scope, CancellationToken.None).ConfigureAwait(false);
                revision = current?.Revision ?? 0;
                known = KnownResources(current);
                pending.RemoveAll(item => known.Contains(item.Id));
            }
        }
        catch (Exception)
        {
            // Preserve the original failure or cancellation even if the store cannot answer.
        }
        foreach (var item in pending)
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, ResourceManagerErrorCodes.RecoveryIncompleteDiagnostic,
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.RecoveryIncomplete, item.Id)) { Resource = item.Id });
        }
        return revision;
    }

    private static HashSet<ResourceId> KnownResources(ResourceManagerSnapshot? current)
        => current is null ? [] : current.Resources.Concat(current.PendingReleases).Select(item => item.Id).ToHashSet();

    private async ValueTask<ProviderResourcePlan?> PlanAsync(Resource resource, List<ResourceDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        try
        {
            var plan = await _providers[resource.Id.Category].PlanAsync(resource, cancellationToken).ConfigureAwait(false);
            if (plan?.Children is not null && !plan.Children.Any(child => child is null))
            {
                return plan;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Provider details must stay out of local results and HTTP responses.
        }
        diagnostics.Add(ProviderFailed(resource.Id));
        return null;
    }

    private static ResourceDiagnostic ProviderFailed(ResourceId id)
        => Error(ResourceManagerErrorCodes.ProviderFailedDiagnostic, id, ResourceManagerErrorMessages.ProviderFailed);

    internal async ValueTask<ResourceManagerResult<ResourceDeployResult>> DeleteAsync(ResourceManagerSnapshot current,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<ResourceDiagnostic>();
        var pending = Recorded(current).ToList();
        await ReleaseAsync(current, pending, diagnostics, cancellationToken).ConfigureAwait(false);
        if (pending.Count != 0)
        {
            if (!pending.Select(item => item.Id).SequenceEqual(current.PendingReleases.Select(item => item.Id)))
            {
                var recovery = current with { PendingReleases = pending.AsReadOnly() };
                if (!await _context.Store.TryCommitAsync(recovery, current.Revision, CancellationToken.None).ConfigureAwait(false))
                {
                    var latest = await _context.Store.GetAsync(current.Scope, CancellationToken.None).ConfigureAwait(false);
                    return ResourceManagerOperations.Conflict(latest?.Revision ?? 0);
                }
                current = recovery;
            }
            return new ResourceManagerError(ResourceManagerErrorCodes.ReleaseIncomplete, ResourceManagerErrorMessages.DeleteIncomplete)
            {
                Revision = current.Revision,
                Diagnostics = diagnostics
            };
        }
        if (!await _context.Store.TryDeleteAsync(current.Scope, current.Revision, cancellationToken).ConfigureAwait(false))
        {
            return ResourceManagerOperations.Conflict(current.Revision);
        }
        return new ResourceDeployResult(current.Scope, current.Revision, diagnostics);
    }

    private static List<PlanEntry> OrderChildren(ResourceScope scope, List<PlanEntry> planned, DeploymentOutputs outputs)
    {
        var definitions = planned.Select(item => new ResourceDefinition(item.Resource, item.Resource.Id.Category)).ToArray();
        var entries = planned.ToDictionary(item => item.Resource.Id);
        var prerequisites = outputs.Prerequisites.ToDictionary();
        foreach (var item in planned.Where(item => item.Plan.Children.Count > 0))
        {
            var id = item.Resource.Id;
            prerequisites[id] = [.. prerequisites.GetValueOrDefault(id) ?? [], .. item.Plan.Children.Select(child => child.Id)];
        }
        var graph = ResourceManagerManifest.Create(new ResourceModel(scope, definitions), prerequisites);
        return graph.ApplyOrder.Select(resource => entries[resource.Id]).ToList();
    }

    private async Task ValidateAsync(Resource resource, List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var validation = new ResourceValidationContext();
        await resource.ValidateAsync(validation, cancellationToken).ConfigureAwait(false);
        diagnostics.AddRange(Stamp(validation.Diagnostics, resource.Id));
        if (!_providers.ContainsKey(resource.Id.Category))
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.ProviderMissingDiagnostic,
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ProviderMissing, resource.Id, resource.Id.Category))
            {
                Resource = resource.Id
            });
        }
    }

    private async ValueTask<bool> ReconcileAsync(ResourceScope scope, PlanEntry item, DeploymentOutputs outputs,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var resource = item.Resource;
        var provider = _providers[resource.Id.Category];
        var operation = new ProviderResourceOperationContext
        {
            Address = new ResourceAddress(scope, resource.Id),
            Resource = resource,
            Plan = item.Plan,
            Outputs = outputs.Available
        };
        var started = _clock.GetTimestamp();
        var delay = TimeSpan.FromMilliseconds(25);
        var maxDelay = TimeSpan.FromSeconds(1);
        ProviderResourceReconcileResult result;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                result = await provider.ReconcileAsync(operation, cancellationToken).ConfigureAwait(false);
                if (result?.Diagnostics is null || result.Outputs is null)
                {
                    diagnostics.Add(ProviderFailed(resource.Id));
                    return false;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                diagnostics.Add(ProviderFailed(resource.Id));
                return false;
            }
            if (result.State != ProviderResourceReconcileState.Pending)
            {
                break;
            }

            var remaining = _readinessTimeout - _clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var wait = delay < remaining ? delay : remaining;
            // Task.Delay uses whole milliseconds. Round up to avoid a zero-duration timer near the deadline.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), _clock, cancellationToken)
                .ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks));
        }

        cancellationToken.ThrowIfCancellationRequested();
        diagnostics.AddRange(Stamp(result.Diagnostics, resource.Id));
        if (result.State == ProviderResourceReconcileState.Pending)
        {
            diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.ReconcileTimedOutDiagnostic,
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReconcileTimedOut, resource.Id, _readinessTimeout)) { Resource = resource.Id });
            return false;
        }
        if (result.State != ProviderResourceReconcileState.Ready)
        {
            if (!result.Diagnostics.Any(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error))
            {
                diagnostics.Add(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.ReconcileFailedDiagnostic,
                    string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReconcileFailed, resource.Id)) { Resource = resource.Id });
            }
            return false;
        }

        if (result.Diagnostics.Any(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error))
        {
            return false;
        }
        outputs.Record(operation.Address, result.Outputs);
        return true;
    }

    // A failed delete leaves the original deployment readable while its unconfirmed releases are pending.
    private static IEnumerable<DeployedResource> Recorded(ResourceManagerSnapshot snapshot)
    {
        if (snapshot.PendingReleases.Count == 0)
        {
            return snapshot.Resources;
        }

        // A child can still be pending from an earlier revision that kept its owner. Keep the
        // child before the owner in apply order so the owner is released first on a later retry.
        var active = snapshot.Resources.Select(item => item.Id).ToHashSet();
        var pending = snapshot.PendingReleases.Where(item => !active.Contains(item.Id)).DistinctBy(item => item.Id).ToArray();
        var children = pending.Where(item => item.Owner.HasValue).ToLookup(item => item.Owner!.Value);
        return snapshot.Resources.SelectMany(item => children[item.Id].Append(item))
            .Concat(pending.Where(item => item.Owner is not { } owner || !active.Contains(owner)));
    }

    private async ValueTask ReleaseAsync(ResourceManagerSnapshot previous, List<DeployedResource> pending,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken,
        ResourceDiagnosticSeverity failureSeverity = ResourceDiagnosticSeverity.Error)
    {
        if (pending.Count == 0)
        {
            return;
        }
        var model = await ResourceDocuments.ReadAsync(previous, cancellationToken).ConfigureAwait(false);
        var active = previous.Resources.Where(item => item.Owner is null).Select(item => item.Id).ToHashSet();
        var resources = model.Definitions.Where(entry => active.Contains(entry.Resource.Id))
            .ToDictionary(entry => entry.Resource.Id, entry => entry.Resource);
        var children = new Dictionary<ResourceId, List<Resource>>();
        foreach (var item in pending)
        {
            if (item.Owner is null && !resources.ContainsKey(item.Id))
            {
                resources.Add(item.Id, await ResourceDocuments.ReadAsync(previous.Scope, item, cancellationToken).ConfigureAwait(false));
            }
            if (item.Owner is { } owner)
            {
                var child = await ResourceDocuments.ReadAsync(previous.Scope, item, cancellationToken).ConfigureAwait(false);
                resources.Add(item.Id, child);
                if (!children.TryGetValue(owner, out var owned))
                {
                    children.Add(owner, owned = []);
                }
                owned.Add(child);
            }
        }

        // Remove only confirmed IDs so an interruption leaves the outstanding work in apply order.
        for (var index = pending.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var removed = pending[index];
            var operation = new ProviderResourceOperationContext
            {
                Address = new ResourceAddress(previous.Scope, removed.Id),
                Resource = resources[removed.Id],
                Plan = new ProviderResourcePlan { Children = children.GetValueOrDefault(removed.Id) ?? [] },
                Outputs = previous.Outputs
            };
            try
            {
                if (_providers.TryGetValue(removed.Id.Category, out var provider) &&
                    await provider.ReleaseAsync(operation, cancellationToken).ConfigureAwait(false))
                {
                    pending.RemoveAt(index);
                    continue;
                }
                diagnostics.Add(ReleaseIncomplete(removed.Id));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                diagnostics.Add(ProviderFailed(removed.Id) with { Severity = failureSeverity });
            }
        }
    }

    private static ResourceDiagnostic ReleaseIncomplete(ResourceId id)
        => new(ResourceDiagnosticSeverity.Warning, ResourceManagerErrorCodes.ReleaseIncompleteDiagnostic,
            string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ReleaseIncomplete, id)) { Resource = id };

    private static ResourceManagerError Failure(string code, long revision, List<ResourceDiagnostic> diagnostics)
        => new(code, diagnostics.FirstOrDefault(item => item.Severity == ResourceDiagnosticSeverity.Error)?.Message
            ?? (code == ResourceManagerErrorCodes.ReconcileFailed ? ResourceManagerErrorMessages.ReconciliationFailed : ResourceManagerErrorMessages.ModelInvalid))
        {
            Diagnostics = diagnostics,
            Revision = revision
        };

    private static ResourceDiagnostic Error(string code, ResourceId id, string format)
        => new(ResourceDiagnosticSeverity.Error, code, string.Format(CultureInfo.CurrentCulture, format, id)) { Resource = id };

    private static IEnumerable<ResourceDiagnostic> Stamp(IEnumerable<ResourceDiagnostic> diagnostics, ResourceId resource)
        => diagnostics.Select(diagnostic => diagnostic.Resource is null ? diagnostic with { Resource = resource } : diagnostic);

    private static bool HasError(List<ResourceDiagnostic> diagnostics)
        => diagnostics.Exists(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);

    private sealed record PlanEntry(Resource Resource, ProviderResourcePlan Plan, ResourceId? Owner, ReadOnlyMemory<byte> Document);
}
